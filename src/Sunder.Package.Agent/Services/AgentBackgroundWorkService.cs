using System.Threading.Channels;
using Sunder.Package.Agent.Shared.Execution;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Services;

public sealed class AgentBackgroundWorkService : IAsyncDisposable
{
    private const int QueueCapacity = 128;

    private readonly object _syncRoot = new();
    private readonly HashSet<Task> _activeTasks = [];
    private AgentRuntimeWorkerCancellation _lifetime = new();
    private Channel<Func<CancellationToken, Task>> _queue = CreateQueue();
    private Task? _worker;
    private Task? _drain;
    private bool _disposed;

    internal bool IsRunning
    {
        get
        {
            lock (_syncRoot)
            {
                return !_lifetime.IsCancellationRequested && _worker is { IsCompleted: false };
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_drain is not null)
            {
                if (!_drain.IsCompleted) throw new InvalidOperationException("Background work is stopping.");
                _lifetime.Dispose();
                _lifetime = new();
                _queue = CreateQueue();
                _worker = null;
                _drain = null;
            }
            var lifetimeToken = _lifetime.Token;
            _worker ??= AgentServiceOwnedTask.Run(() => ProcessQueueAsync(lifetimeToken));
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_syncRoot)
        {
            if (_drain is null)
            {
                var pending = _activeTasks.ToList();
                if (_worker is not null) pending.Add(_worker);
                pending.Add(_lifetime.CancelAsync());
                _queue.Writer.TryComplete();
                _drain = Task.WhenAll(pending);
            }
            return _drain.WaitAsync(cancellationToken);
        }
    }

    internal void SignalStop() => _ = Volatile.Read(ref _lifetime).CancelAsync();

    internal bool TryQueue(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_syncRoot)
        {
            return !_lifetime.IsCancellationRequested && !_disposed && _queue.Writer.TryWrite(work);
        }
    }

    internal Task<T> RunOwnedAsync<T>(
        Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        CancellationTokenSource linked;
        TaskCompletionSource start;
        TaskCompletionSource<T> completion;
        TaskCompletionSource drained;
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lifetime.IsCancellationRequested)
            {
                throw new OperationCanceledException("Agent background work is stopping.", _lifetime.Token);
            }
            linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            // Gate user code until its drain task is visible to concurrent shutdown.
            start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeTasks.Add(drained.Task);
            _ = AgentServiceOwnedTask.Run(() => RunOwnedCoreAsync(work, linked, start.Task, completion, drained));
            start.TrySetResult();
        }
        return completion.Task;
    }

    public async ValueTask DisposeAsync()
    {
        bool release;
        lock (_syncRoot)
        {
            release = !_disposed;
            _disposed = true;
        }
        try { await StopAsync().ConfigureAwait(false); }
        finally { if (release) _lifetime.Dispose(); }
    }

    private static Channel<Func<CancellationToken, Task>> CreateQueue()
        => Channel.CreateBounded<Func<CancellationToken, Task>>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

    private async Task RunOwnedCoreAsync<T>(
        Func<CancellationToken, Task<T>> work,
        CancellationTokenSource linked,
        Task start,
        TaskCompletionSource<T> completion,
        TaskCompletionSource drained)
    {
        try
        {
            await start.ConfigureAwait(false);
            completion.TrySetResult(await work(linked.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
        finally
        {
            linked.Dispose();
            drained.TrySetResult();
            lock (_syncRoot)
            {
                _activeTasks.Remove(drained.Task);
            }
        }
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(cancellationToken))
            {
                if (cancellationToken.IsCancellationRequested) return;
                try
                {
                    await work(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    // Individual work owners log failures; one item must not stop the queue.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
