using System.Diagnostics;
using System.Text;

namespace Sunder.Agent.Execution.Common;

public sealed record ProcessRunOptions(
    int TimeoutSeconds,
    int MaxOutputLength,
    string? StandardInput = null,
    IProgress<string>? Progress = null)
{
    internal CommandOutputWindow? LiveOutput { get; init; }
    // A remote supervisor can acknowledge launch before forwarding user output.
    internal char? StandardOutputStartMarker { get; init; }
    // Some attached workers own a remote command for the lifetime of stdin.
    internal bool CloseInputToTerminate { get; init; }
}

public sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool WasTruncated,
    Exception? StartException = null)
{
    public bool StartFailed => StartException is not null;

    public string CombinedOutput => string.Concat(StandardOutput, StandardError);
}

public static class BoundedProcessRunner
{
    public const int MaximumTimeoutSeconds = ProcessExecutionLimits.MaximumTimeoutSeconds;
    public const int MaximumOutputLength = ProcessExecutionLimits.MaximumOutputLength;

    public static async Task<ProcessRunResult> RunAsync(
        ProcessStartInfo startInfo,
        ProcessRunOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        try { return await RunCoreAsync(startInfo, options, cancellationToken).ConfigureAwait(false); }
        finally { options.LiveOutput?.Complete(); }
    }

    private static async Task<ProcessRunResult> RunCoreAsync(
        ProcessStartInfo startInfo, ProcessRunOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateOptions(startInfo, options);
        using var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };

        try
        {
            process.Start();
            if (options.StandardOutputStartMarker is null) options.LiveOutput?.MarkStarted();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProcessRunResult(127, string.Empty, string.Empty, TimedOut: false, WasTruncated: false, StartException: ex);
        }

        Task<BoundedProcessOutput>? stdoutTask = null;
        Task<BoundedProcessOutput>? stderrTask = null;
        Task? stdinTask = null;
        CancellationTokenSource? timeoutCts = null;

        try
        {
            stdoutTask = ReadToEndBoundedAsync(process.StandardOutput, options, cancellationToken, options.StandardOutputStartMarker);
            stderrTask = ReadToEndBoundedAsync(process.StandardError, options, cancellationToken);
            stdinTask = WriteStandardInputAsync(process, options.StandardInput, cancellationToken);
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            var exitTask = process.WaitForExitAsync(timeoutCts.Token);
            await WaitForOperationsAsync(timeoutCts.Token, exitTask, stdinTask, stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            await TerminateAsync(process, options).ConfigureAwait(false);
            await ObserveTaskAsync(stdinTask).ConfigureAwait(false);
            var timeoutStdout = await CompleteOutputTaskAsync(stdoutTask).ConfigureAwait(false);
            var timeoutStderr = await CompleteOutputTaskAsync(stderrTask).ConfigureAwait(false);
            return new ProcessRunResult(
                124,
                timeoutStdout.Content,
                timeoutStderr.Content,
                TimedOut: true,
                timeoutStdout.WasTruncated || timeoutStderr.WasTruncated);
        }
        catch (OperationCanceledException)
        {
            await TerminateAsync(process, options).ConfigureAwait(false);
            ObserveFaults(stdoutTask);
            ObserveFaults(stderrTask);
            ObserveFaults(stdinTask);
            throw;
        }
        catch
        {
            await TerminateAsync(process, options).ConfigureAwait(false);
            ObserveFaults(stdoutTask);
            ObserveFaults(stderrTask);
            ObserveFaults(stdinTask);
            throw;
        }
        finally
        {
            timeoutCts?.Dispose();
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new ProcessRunResult(
            process.ExitCode,
            stdout.Content,
            stderr.Content,
            TimedOut: false,
            stdout.WasTruncated || stderr.WasTruncated);
    }

    private static void ValidateOptions(ProcessStartInfo startInfo, ProcessRunOptions options)
    {
        if (string.IsNullOrWhiteSpace(startInfo.FileName))
        {
            throw new ArgumentException("Process file name cannot be empty.", nameof(startInfo));
        }

        if (options.TimeoutSeconds is <= 0 or > MaximumTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.TimeoutSeconds, $"Process timeout must be between 1 and {MaximumTimeoutSeconds} seconds.");
        }

        if (options.MaxOutputLength is <= 0 or > MaximumOutputLength)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxOutputLength, $"Maximum output length must be between 1 and {MaximumOutputLength} characters.");
        }

        if (startInfo.UseShellExecute)
        {
            throw new ArgumentException("Bounded process execution requires UseShellExecute to be false.", nameof(startInfo));
        }

        if (!startInfo.RedirectStandardOutput || !startInfo.RedirectStandardError)
        {
            throw new ArgumentException("Bounded process execution requires redirected standard output and standard error.", nameof(startInfo));
        }

        if (options.StandardInput is not null && !startInfo.RedirectStandardInput)
        {
            throw new ArgumentException("Standard input must be redirected when input content is provided.", nameof(startInfo));
        }
        if (options.CloseInputToTerminate && (!startInfo.RedirectStandardInput || options.StandardInput is not null))
        {
            throw new ArgumentException("An attached worker needs a dedicated, redirected input stream.", nameof(options));
        }
    }

    private static async Task WaitForOperationsAsync(CancellationToken cancellationToken, params Task[] operations)
    {
        var pending = operations.ToList();
        while (pending.Count > 0)
        {
            // An exited launcher can leave a pipe open in a descendant. The
            // command deadline also bounds the remaining stream operations.
            var completed = await Task.WhenAny(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            pending.Remove(completed);
        }
    }

    private static async Task<BoundedProcessOutput> ReadToEndBoundedAsync(
        StreamReader reader,
        ProcessRunOptions options,
        CancellationToken cancellationToken,
        char? startMarker = null)
    {
        var buffer = new char[4097];
        var builder = new StringBuilder(capacity: Math.Min(options.MaxOutputLength, buffer.Length));
        var wasTruncated = false;
        var carry = 0;

        while (true)
        {
            var received = await reader.ReadAsync(buffer.AsMemory(carry, 4096), cancellationToken).ConfigureAwait(false);
            var read = carry + received;
            if (read == 0)
            {
                break;
            }
            if (startMarker is { } marker)
            {
                startMarker = null;
                if (buffer[0] == marker)
                {
                    options.LiveOutput?.MarkStarted();
                    if (--read == 0) continue;
                    buffer.AsSpan(1, read).CopyTo(buffer);
                }
            }

            // Keep a split scalar on its own stream until its other half arrives.
            // Otherwise a simultaneous stderr chunk could split it in the combined log.
            var trailing = received > 0 && char.IsHighSurrogate(buffer[read - 1]) ? buffer[--read] : '\0';
            if (received == 0) buffer[0] = '\uFFFD';
            options.LiveOutput?.Append(buffer.AsSpan(0, read));
            if (options.Progress is { } progress)
            {
                var progressLine = NormalizeProgressChunk(new string(buffer, 0, read));
                if (!string.IsNullOrWhiteSpace(progressLine))
                {
                    progress.Report(progressLine);
                }
            }

            if (!wasTruncated)
            {
                var count = Math.Min(read, options.MaxOutputLength - builder.Length);
                wasTruncated = count < read;
                if (wasTruncated && count > 0 && char.IsHighSurrogate(buffer[count - 1])) count--;
                builder.Append(buffer, 0, count);
            }
            carry = trailing == '\0' ? 0 : 1;
            if (carry != 0) buffer[0] = trailing;
        }

        return new BoundedProcessOutput(builder.ToString(), wasTruncated);
    }

    private static async Task WriteStandardInputAsync(Process process, string? standardInput, CancellationToken cancellationToken)
    {
        if (standardInput is null)
        {
            return;
        }

        try
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex is IOException or InvalidOperationException) && !cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
            }
        }
    }

    private static string NormalizeProgressChunk(string chunk)
        => chunk.Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? string.Empty;

    private static async Task TerminateAsync(Process process, ProcessRunOptions options)
    {
        if (options.CloseInputToTerminate)
        {
            try
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
            {
                TryKill(process);
                await WaitForExitAfterKillAsync(process).ConfigureAwait(false);
                throw new IOException("The attached command's termination could not be confirmed.", error);
            }
        }

        TryKill(process);
        await WaitForExitAfterKillAsync(process).ConfigureAwait(false);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                if (!UnixProcessTree.TryKill(process.Id))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
        catch
        {
        }
    }

    private static async Task WaitForExitAfterKillAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task<BoundedProcessOutput> CompleteOutputTaskAsync(Task<BoundedProcessOutput>? task)
    {
        if (task is null)
        {
            return new BoundedProcessOutput(string.Empty, WasTruncated: false);
        }

        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            ObserveFaults(task);
            return new BoundedProcessOutput(string.Empty, WasTruncated: false);
        }
    }

    private static async Task ObserveTaskAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            ObserveFaults(task);
        }
    }

    private static void ObserveFaults(Task? task)
    {
        if (task is null)
        {
            return;
        }

        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private sealed record BoundedProcessOutput(string Content, bool WasTruncated);
}
