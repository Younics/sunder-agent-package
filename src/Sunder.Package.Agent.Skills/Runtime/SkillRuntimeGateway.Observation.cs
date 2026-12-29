#if SUNDER_SKILLS_APP
using Microsoft.Extensions.Logging;

namespace Sunder.Package.Agent.Skills.Runtime;

internal sealed partial class SkillAppRuntimeGateway
{
    private async Task ObserveChangesOnceAsync(
        Action markAvailable,
        CancellationToken cancellationToken)
    {
        var connected = false;
        await foreach (var _ in _client.ChangesAsync(cancellationToken))
        {
            if (!connected)
            {
                connected = true;
                markAvailable();
                // The Worker subscribes before emitting its initial signal.
                // The first query will already include everything up to it.
                if (_observer.TryCompleteInitialObservation()) continue;
            }
            SkillsChanged?.Invoke();
        }
    }

    private void LogObservationRetry(Exception exception, TimeSpan retryDelay)
        => _logger.LogWarning(
            "Retrying Skills owner change observation after {RetryDelayMilliseconds} ms ({ExceptionType}).",
            retryDelay.TotalMilliseconds,
            exception.GetType().Name);
}
#endif
