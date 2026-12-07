using System.Collections.Concurrent;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Mcp;

// One instance per App activation. Views observe accepted work; closing a view never cancels it.
[SunderPackageCodeRole(SunderPackageCodeRole.App)]
internal sealed class McpSettingsJobs(IBackgroundTaskQueue queue) : IDisposable
{
    internal const string ImportGroup = "mcp.import";
    private readonly ConcurrentDictionary<string, Job> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _retirement = new();

    internal event Action? Changed;
    internal static string ServerGroup(string id) => "mcp.server." + id;
    internal bool IsActive(string group) => _active.ContainsKey(group);
    internal bool IsConnecting(string group) => _active.TryGetValue(group, out var job) && job.Connection;
    internal bool CanCancel(string group) => _active.TryGetValue(group, out var job) && job.Snapshot?.CanCancel == true;
    internal void Cancel(string group)
    {
        if (_active.TryGetValue(group, out var job) && job.Snapshot is { CanCancel: true } snapshot)
            queue.Cancel(snapshot.TaskId);
    }

    internal async Task<T> RunAsync<T>(string group, string title, bool connection, bool canCancel,
        Func<BackgroundTaskContext, Task<T>> execute)
    {
        var retirement = _retirement.Token;
        var job = new Job(connection);
        if (!_active.TryAdd(group, job)) throw new InvalidOperationException("An operation is already pending for this MCP server.");
        var correlation = Guid.NewGuid().ToString("N");
        var terminal = new TaskCompletionSource<BackgroundTaskSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        T result = default!;
        Exception? failure = null;
        void Observe(BackgroundTaskSnapshot snapshot)
        {
            if (!snapshot.Metadata.TryGetValue("mcp.job", out var id) || id != correlation) return;
            if (snapshot.IsTerminal) terminal.TrySetResult(snapshot);
            else
            {
                var previous = Interlocked.Exchange(ref job.Snapshot, snapshot);
                if (previous?.CanCancel != snapshot.CanCancel) Changed?.Invoke();
            }
        }
        void OnChanged(object? sender, BackgroundTaskChangedEventArgs args) => Observe(args.Snapshot);
        queue.TaskChanged += OnChanged;
        try
        {
            var accepted = queue.Enqueue(new(title, group, BackgroundTaskIndicator.Settings, BackgroundTaskConcurrencyMode.SequentialWithinGroup,
                canCancel, async context =>
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    try { result = await execute(context).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        failure = ex;
                        // Raw parser, peer and OAuth errors must not enter the shell's persistent task history.
                        throw new InvalidOperationException(connection
                            ? "MCP connection operation failed. See server Diagnostics."
                            : "MCP settings operation failed. Check the configuration and try again.");
                    }
                }, new Dictionary<string, string> { ["mcp.job"] = correlation }));
            // Enqueue may have published running or even cancelling before returning its queued snapshot.
            Interlocked.CompareExchange(ref job.Snapshot, accepted, null);
            if (accepted.IsTerminal) terminal.TrySetResult(accepted);
            Changed?.Invoke();
            var finished = await terminal.Task.WaitAsync(retirement).ConfigureAwait(false);
            if (finished.State == BackgroundTaskState.Cancelled) throw new OperationCanceledException();
            if (finished.State == BackgroundTaskState.Failed)
                throw failure ?? new InvalidOperationException(finished.ErrorMessage ?? "The MCP operation failed.");
            return result;
        }
        finally
        {
            queue.TaskChanged -= OnChanged;
            _active.TryRemove(group, out _);
            Changed?.Invoke();
        }
    }

    public void Dispose()
    {
        _retirement.Cancel();
        _retirement.Dispose();
    }

    private sealed class Job(bool connection)
    {
        public bool Connection { get; } = connection;
        public BackgroundTaskSnapshot? Snapshot;
    }
}
