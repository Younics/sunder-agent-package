namespace Sunder.Package.Agent.Services;

// Writes and dispatch completions wake the owner immediately. A bounded scan
// still discovers work left by a previous process, missed notifications,
// expired leases and providers that return without a local write.
internal sealed class AgentDispatcherSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);
    private readonly TimeProvider _clock;
    private long _lastActivity;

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
