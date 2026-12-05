using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace Sunder.Package.Agent.Mcp.Services;

internal static class McpCommandResolver
{
    private static readonly TimeSpan ShellProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShellProbeDrainTimeout = TimeSpan.FromSeconds(2);

    public static async Task<StdioClientTransportOptions> ResolveAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> environmentVariables,
        Action<string> standardError,
        ILogger logger,
        CancellationToken cancellationToken,
        string? installedNodeExecutable = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (server.CommandParts.Length == 0)
        {
            throw new InvalidOperationException($"MCP server '{server.DisplayName}' is missing a command.");
        }

        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        // A desktop Worker may have neither a profile directory nor PATH in its launch environment.
        if (OperatingSystem.IsWindows())
        {
            environment.TryAdd("USERPROFILE", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            environment.TryAdd("APPDATA", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            environment.TryAdd("LOCALAPPDATA", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }
        else
        {
            environment.TryAdd("HOME", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }

        var serverSetsPath = environmentVariables.Keys.Contains("PATH", environment.Comparer);
        if (!serverSetsPath && string.IsNullOrWhiteSpace(environment.GetValueOrDefault("PATH")))
        {
            environment["PATH"] = OperatingSystem.IsWindows()
                ? string.Join(Path.PathSeparator, Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
                    Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User))
                : await TryReadLoginShellPathAsync(environment, logger, cancellationToken).ConfigureAwait(false);
        }
        // Server secrets go to the server, never to the login-shell probe.
        foreach (var (name, value) in environmentVariables)
        {
            environment[name] = value;
        }

        var workingDirectory = ResolveWorkingDirectory(server.WorkingDirectory);
        var command = server.CommandParts[0];
        if (!serverSetsPath && IsNodeCommand(command) && installedNodeExecutable is { Length: > 0 }
            && Path.IsPathFullyQualified(installedNodeExecutable) && IsExecutableFile(installedNodeExecutable))
        {
            command = installedNodeExecutable;
            var nodeDirectory = Path.GetDirectoryName(command)!;
            var userPath = environment.GetValueOrDefault("PATH");
            environment["PATH"] = string.IsNullOrEmpty(userPath) ? nodeDirectory : nodeDirectory + Path.PathSeparator + userPath;
        }
        else if (!HasPathSeparator(command))
        {
            command = ResolveBareCommand(command, environment.GetValueOrDefault("PATH"), environment.GetValueOrDefault("PATHEXT"), workingDirectory)
                ?? throw new FileNotFoundException($"Could not find '{command}' on the Runtime host user's PATH.");
        }
        else if (!Path.IsPathFullyQualified(command))
        {
            command = Path.GetFullPath(command, Path.GetFullPath(workingDirectory ?? Environment.CurrentDirectory));
        }

        return new StdioClientTransportOptions
        {
            Name = server.DisplayName,
            Command = command,
            Arguments = server.CommandParts[1..],
            WorkingDirectory = workingDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment,
            StandardErrorLines = standardError,
        };
    }

    internal static string? ResolveBareCommand(string command, string? path, string? pathExtensions = null, string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(command) || HasPathSeparator(command))
        {
            return null;
        }

        var baseDirectory = Path.GetFullPath(workingDirectory ?? Environment.CurrentDirectory);
        const StringSplitOptions options = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        var extensions = OperatingSystem.IsWindows() && !Path.HasExtension(command)
            ? (pathExtensions ?? ".COM;.EXE;.BAT;.CMD").Split(';', options)
            : [];
        foreach (var directory in (path ?? string.Empty).Split(Path.PathSeparator, options))
        {
            var candidate = Path.GetFullPath(Path.Combine(directory.Trim('"'), command), baseDirectory);
            if (OperatingSystem.IsWindows())
            {
                if (Path.HasExtension(command) && File.Exists(candidate))
                {
                    return candidate;
                }
                // Node distributions also ship extensionless POSIX shims on Windows.
                foreach (var extension in extensions)
                {
                    var extendedCandidate = candidate + extension;
                    if (File.Exists(extendedCandidate))
                    {
                        return extendedCandidate;
                    }
                }
            }
            else if (IsExecutableFile(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsNodeCommand(string command)
        => OperatingSystem.IsWindows()
            ? command.Equals("node", StringComparison.OrdinalIgnoreCase) || command.Equals("node.exe", StringComparison.OrdinalIgnoreCase)
            : command == "node";

    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        const UnixFileMode executeBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & executeBits) != 0;
    }

    internal static string? ResolveWorkingDirectory(string? configuredWorkingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredWorkingDirectory))
        {
            return configuredWorkingDirectory.Trim();
        }

        var currentDirectory = Environment.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(currentDirectory)
            && Directory.Exists(currentDirectory)
            && !string.Equals(Path.GetFullPath(currentDirectory), Path.GetPathRoot(currentDirectory), StringComparison.Ordinal))
        {
            return null;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) || !Directory.Exists(home) ? null : home;
    }

    private static async Task<string?> TryReadLoginShellPathAsync(
        IReadOnlyDictionary<string, string?> baseEnvironment,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var shell = baseEnvironment.GetValueOrDefault("SHELL");
        if (!IsShellPath(shell))
        {
            // Desktop Workers may not inherit SHELL. Ask the account database, including directory users.
            var mac = OperatingSystem.IsMacOS();
            var lookup = mac ? "/usr/bin/id" : "/usr/bin/getent";
            if (File.Exists(lookup))
            {
                var account = await ReadProbeOutputAsync(lookup, mac ? ["-P"] : ["passwd", Environment.UserName],
                    baseEnvironment, logger, ShellProbeTimeout, cancellationToken).ConfigureAwait(false);
                shell = account?.TrimEnd('\r', '\n').Split(':').LastOrDefault();
            }
            if (!IsShellPath(shell))
            {
                shell = mac ? "/bin/zsh" : "/bin/sh";
            }
        }

        return await TryReadLoginShellPathAsync(
            shell!,
            baseEnvironment,
            logger,
            ShellProbeTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsShellPath(string? shell)
        => !string.IsNullOrWhiteSpace(shell) && Path.IsPathFullyQualified(shell) && File.Exists(shell);

    internal static async Task<string?> TryReadLoginShellPathAsync(
        string shell,
        IReadOnlyDictionary<string, string?> baseEnvironment,
        ILogger logger,
        TimeSpan probeTimeout,
        CancellationToken cancellationToken)
    {
        // Version managers commonly initialize in the interactive profile. Frame only the exported
        // PATH so a welcome banner (or the login shell's list syntax) cannot alter command lookup.
        const string printPath = """exec /bin/sh -c 'printf "\000%s\000" "$PATH"'""";
        var output = await ReadProbeOutputAsync(shell, ["-ilc", printPath], baseEnvironment,
            logger, probeTimeout, cancellationToken).ConfigureAwait(false);
        if (output is not { Length: >= 2 } || output[^1] != '\0')
        {
            return null;
        }
        var start = output.LastIndexOf('\0', output.Length - 2);
        return start < 0 ? null : output[(start + 1)..^1];
    }

    private static async Task<string?> ReadProbeOutputAsync(
        string executable,
        string[] arguments,
        IReadOnlyDictionary<string, string?> baseEnvironment,
        ILogger logger,
        TimeSpan probeTimeout,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(probeTimeout);
        Process? process = null;
        Task<string>? outputTask = null;
        Task? errorTask = null;
        try
        {
            process = new Process
            {
                StartInfo = new ProcessStartInfo(executable)
                {
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                },
            };
            foreach (var argument in arguments)
            {
                process.StartInfo.ArgumentList.Add(argument);
            }
            process.StartInfo.Environment.Clear();
            foreach (var item in baseEnvironment)
            {
                if (item.Value is not null)
                {
                    process.StartInfo.Environment[item.Key] = item.Value;
                }
            }

            if (!process.Start())
            {
                return null;
            }

            process.StandardInput.Close();
            outputTask = process.StandardOutput.ReadToEndAsync();
            errorTask = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(outputTask, errorTask).WaitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? await outputTask.ConfigureAwait(false) : null;
        }
        catch (OperationCanceledException)
        {
            await TerminateAndDrainAsync(process, outputTask, errorTask, logger).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogDebug("Timed out while probing login-shell PATH for MCP command resolution.");
            return null;
        }
        catch (Exception ex)
        {
            await TerminateAndDrainAsync(process, outputTask, errorTask, logger).ConfigureAwait(false);
            logger.LogDebug(ex, "Failed to probe login-shell PATH for MCP command resolution.");
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task TerminateAndDrainAsync(
        Process? process,
        Task? outputTask,
        Task? errorTask,
        ILogger logger)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Failed to terminate the login-shell PATH probe process tree.");
        }

        using (var drain = new CancellationTokenSource(ShellProbeDrainTimeout))
        {
            try
            {
                await process.WaitForExitAsync(drain.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Failed to drain the login-shell PATH probe process.");
            }
        }

        var readers = new[] { outputTask, errorTask }.Where(static task => task is not null).Cast<Task>().ToArray();
        if (readers.Length == 0)
        {
            return;
        }

        using var readerDrain = new CancellationTokenSource(ShellProbeDrainTimeout);
        try
        {
            await Task.WhenAll(readers).WaitAsync(readerDrain.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Failed to drain login-shell PATH probe output.");
        }
    }

    private static bool HasPathSeparator(string command)
        => command.Contains(Path.DirectorySeparatorChar)
           || command.Contains(Path.AltDirectorySeparatorChar)
           || Path.IsPathRooted(command);
}
