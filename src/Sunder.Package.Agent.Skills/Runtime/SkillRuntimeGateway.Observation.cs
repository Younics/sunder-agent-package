#if SUNDER_SKILLS_APP
using Microsoft.Extensions.Logging;

namespace Sunder.Package.Agent.Skills.Runtime;

internal sealed partial class SkillAppRuntimeGateway
{
    private readonly TaskCompletionSource _firstObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task WaitForInitialObservationAsync(CancellationToken token)
    {
        try
        {
            // A stalled subscription must not indefinitely block a usable list.
            await _firstObservation.Task.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A later subscription now needs to refresh the unobserved snapshot.
            _firstObservation.TrySetResult();
        }
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private async Task ObserveChangesOnceAsync(
        Action markAvailable,
        CancellationToken cancellationToken)
    {
        var connected = false;
        try
        {
            await foreach (var _ in _client.ChangesAsync(cancellationToken))
            {
                if (!connected)
                {
                    connected = true;
                    markAvailable();
                    // The Worker subscribes before emitting its initial signal.
                    // The first query will already include everything up to it.
                    if (_firstObservation.TrySetResult()) continue;
                }
                SkillsChanged?.Invoke();
            }
        }
        finally
        {
            // Let the initial read proceed on failure. Reconnection, like any
            // subsequent change, must invalidate the previous snapshot.
            _firstObservation.TrySetResult();
        }
    }

    private void LogObservationRetry(Exception exception, TimeSpan retryDelay)
        => _logger.LogWarning(
            "Retrying Skills owner change observation after {RetryDelayMilliseconds} ms ({ExceptionType}).",
            retryDelay.TotalMilliseconds,
            exception.GetType().Name);
}
#endif
