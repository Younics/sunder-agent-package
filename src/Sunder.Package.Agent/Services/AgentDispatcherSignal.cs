namespace Sunder.Package.Agent.Services;

// Writes and dispatch completions wake the owner immediately. A bounded scan
// still discovers work left by a previous process, missed notifications,
// expired leases and providers that return without a local write.
internal sealed class AgentDispatcherSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);
    private readonly TimeProvider _clock;
    private long _lastActivity;
    private Task _drain = Task.CompletedTask;

    // Called under the owning dispatcher's gate. A cancelled stop waiter must
    // leave a drain that disposal and a second stop can still join.
    internal bool IsDraining => !_drain.IsCompleted;

    internal Task StopAsync(ref AgentRuntimeWorkerCancellation? lifetime, ref Task? worker,
        CancellationToken cancellationToken, Func<Task>? drainActive = null)
    {
        if (lifetime is not null)
        {
            _drain = DrainAsync(lifetime, worker!, drainActive);
            lifetime = null;
            worker = null;
        }
        return _drain.WaitAsync(cancellationToken);
    }

    private async Task DrainAsync(AgentRuntimeWorkerCancellation lifetime, Task worker, Func<Task>? drainActive)
    {
        using (lifetime)
        {
            var cancellation = lifetime.CancelAsync();
            Wake();
            // Leave the gate before waiting for callbacks or enumerating runs.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                await Task.WhenAll(cancellation, worker).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (worker.IsCanceled && !cancellation.IsFaulted)
            {
            }
            finally
            {
                if (drainActive is not null)
                {
                    var active = drainActive();
                    try { await active.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (active.IsCanceled) { }
                }
            }
        }
    }

    internal AgentDispatcherSignal(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        RecordActivity();
    }

    internal TimeSpan Interval => _clock.GetElapsedTime(Volatile.Read(ref _lastActivity)).TotalSeconds switch
    {
        < 2 => TimeSpan.FromMilliseconds(250),
        < 4 => TimeSpan.FromMilliseconds(500),
        < 8 => TimeSpan.FromSeconds(1),
        < 16 => TimeSpan.FromSeconds(2),
        _ => TimeSpan.FromSeconds(4),
    };

    // A claim found by the fallback scan also restores the short retry cadence.
    internal void RecordActivity() => Volatile.Write(ref _lastActivity, _clock.GetTimestamp());

    internal void Wake()
    {
        try
        {
            if (_pending.CurrentCount == 0) _pending.Release();
        }
        catch (SemaphoreFullException) { } // Concurrent notifications coalesce.
        catch (ObjectDisposedException) { } // A store callback raced retirement.
    }

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (await _pending.WaitAsync(Interval, cancellationToken).ConfigureAwait(false)) RecordActivity();
    }

    public void Dispose() => _pending.Dispose();
}
