using System.Collections.Concurrent;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Tests;

internal sealed class SettingsTaskQueueFixture : IBackgroundTaskQueue
{
    private readonly ConcurrentDictionary<Guid, BackgroundTaskSnapshot> _tasks = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    public event EventHandler<BackgroundTaskChangedEventArgs>? TaskChanged;

    public BackgroundTaskSnapshot Enqueue(BackgroundTaskRequest request)
    {
        var id = Guid.NewGuid();
        var token = new CancellationTokenSource();
        _running[id] = token;
        var snapshot = new BackgroundTaskSnapshot(id, request.Title, request.GroupKey, request.Indicator, request.ConcurrencyMode,
            BackgroundTaskState.Running, "", null, request.CanCancel, request.Metadata!, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        Publish(snapshot);
        _ = RunAsync();
        return snapshot;

        async Task RunAsync()
        {
            try
            {
                await request.ExecuteAsync(new(token.Token, text => Report(text), (_, text) => Report(text), text => Report(text)));
                Publish(_tasks[id] with { State = BackgroundTaskState.Completed });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { Publish(_tasks[id] with { State = BackgroundTaskState.Cancelled }); }
            catch (Exception ex) { Publish(_tasks[id] with { State = BackgroundTaskState.Failed, ErrorMessage = ex.Message }); }
            finally { _running.TryRemove(id, out _); token.Dispose(); }
        }
        void Report(string? text) => Publish(_tasks[id] with { StatusText = text ?? "" });
    }

    private void Publish(BackgroundTaskSnapshot snapshot)
    {
        _tasks[snapshot.TaskId] = snapshot;
        TaskChanged?.Invoke(this, new(snapshot));
    }

    public IReadOnlyList<BackgroundTaskSnapshot> ListTasks(string? groupKey = null)
        => _tasks.Values.Where(s => groupKey == null || s.GroupKey == groupKey).ToArray();
    public bool Cancel(Guid taskId)
    {
        if (!_running.TryGetValue(taskId, out var token)) return false;
        token.Cancel();
        return true;
    }
}
