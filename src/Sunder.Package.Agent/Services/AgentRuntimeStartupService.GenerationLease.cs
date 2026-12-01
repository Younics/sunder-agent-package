using Sunder.Package.Agent.Storage;

namespace Sunder.Package.Agent.Services;

internal sealed partial class AgentRuntimeStartupService
{
    private sealed class RuntimeGenerationLease : IAsyncDisposable
    {
        private readonly AgentLocalStore _store;
        private readonly Guid _epoch;
        private readonly AgentRuntimeGenerationOptions _options;
        private readonly Action<Exception> _faulted;
        private readonly CancellationTokenSource _stopping = new();
        private readonly Guid _fenceToken = Guid.NewGuid();
        private Task _heartbeat = Task.CompletedTask;
        private DateTimeOffset _leaseExpiresAtUtc;
        private int _started;
        private int _disposed;
        private int _faultReported;

        public Guid Epoch => _epoch;

        public Guid FenceToken => _fenceToken;

        public RuntimeGenerationLease(
            AgentLocalStore store,
            Guid epoch,
            DateTimeOffset leaseExpiresAtUtc,
            AgentRuntimeGenerationOptions options,
            Action<Exception> faulted)
        {
            _store = store;
            _epoch = epoch;
            _leaseExpiresAtUtc = leaseExpiresAtUtc;
            _options = options;
            _faulted = faulted;
        }

        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
            {
                throw new InvalidOperationException("The Agent Runtime generation lease heartbeat is already started.");
            }

            _heartbeat = HeartbeatAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _store.FenceRuntimeGeneration(_epoch, _fenceToken);
            await _stopping.CancelAsync().ConfigureAwait(false);
            try
            {
                await _heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            finally
            {
                _store.StopRuntimeGeneration(_epoch, _fenceToken, _options.TimeProvider.GetUtcNow());
                _stopping.Dispose();
            }
        }

        private async Task HeartbeatAsync()
        {
            try
            {
                await _options.Delay(
                    _options.HeartbeatInterval,
                    _stopping.Token).ConfigureAwait(false);
                var retryAttempt = 0;
                while (true)
                {
                    var now = _options.TimeProvider.GetUtcNow();
                    var renewalDeadline = _leaseExpiresAtUtc - _options.LeaseSafetyMargin;
                    if (now >= renewalDeadline)
                    {
                        ReportFault(new AgentRuntimeGenerationHeartbeatException(
                            _epoch,
                            new TimeoutException("The Runtime generation lease reached its renewal safety deadline.")));
                        return;
                    }

                    try
                    {
                        var nextExpiration = now + _options.LeaseDuration;
                        if (!await RenewBeforeDeadlineAsync(
                                now,
                                nextExpiration,
                                renewalDeadline).ConfigureAwait(false))
                        {
                            ReportFault(new AgentRuntimeGenerationOwnershipLostException(_epoch));
                            return;
                        }

                        _leaseExpiresAtUtc = nextExpiration;
                        retryAttempt = 0;
                        await _options.Delay(
                            _options.HeartbeatInterval,
                            _stopping.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        now = _options.TimeProvider.GetUtcNow();
                        renewalDeadline = _leaseExpiresAtUtc - _options.LeaseSafetyMargin;
                        if (now >= renewalDeadline)
                        {
                            ReportFault(new AgentRuntimeGenerationHeartbeatException(
                                _epoch,
                                exception));
                            return;
                        }

                        var retryDelay = CalculateRetryDelay(retryAttempt++);
                        var remaining = renewalDeadline - now;
                        if (retryDelay > remaining)
                        {
                            retryDelay = remaining;
                        }
                        await _options.Delay(retryDelay, _stopping.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        private async Task<bool> RenewBeforeDeadlineAsync(
            DateTimeOffset now,
            DateTimeOffset nextExpiration,
            DateTimeOffset renewalDeadline)
        {
            using var deadlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            var renewal = Task.Run(
                () => _store.RenewRuntimeGeneration(
                    _epoch,
                    _fenceToken,
                    _leaseExpiresAtUtc,
                    now,
                    nextExpiration,
                    renewalDeadline,
                    _options.TimeProvider,
                    _options.RenewalCommandTimeoutSeconds,
                    _options.RenewalCommandStarting),
                CancellationToken.None);
            var deadline = _options.DelayUntilDeadline(
                renewalDeadline - now,
                deadlineCancellation.Token);
            var completed = await Task.WhenAny(renewal, deadline).ConfigureAwait(false);
            if (ReferenceEquals(completed, renewal) || renewal.IsCompleted)
            {
                await deadlineCancellation.CancelAsync().ConfigureAwait(false);
                try
                {
                    await deadline.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadlineCancellation.IsCancellationRequested)
                {
                }
                return await renewal.ConfigureAwait(false);
            }

            try
            {
                await deadline.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                try
                {
                    _ = await renewal.ConfigureAwait(false);
                }
                catch
                {
                    // Disposal still observes the bounded renewal before completing the lease heartbeat.
                }
                _stopping.Token.ThrowIfCancellationRequested();
                throw;
            }
            ReportFault(new AgentRuntimeGenerationHeartbeatException(
                _epoch,
                new TimeoutException("The Runtime generation lease renewal did not finish before its safety deadline.")));

            try
            {
                _ = await renewal.ConfigureAwait(false);
            }
            catch
            {
                // The deadline fault is authoritative; the bounded renewal is observed only to avoid an orphan task.
            }
            return false;
        }

        private TimeSpan CalculateRetryDelay(int attempt)
        {
            var shift = Math.Min(attempt, 20);
            var multiplier = 1L << shift;
            var baseTicks = _options.RetryInitialDelay.Ticks > long.MaxValue / multiplier
                ? _options.RetryMaximumDelay.Ticks
                : Math.Min(
                    _options.RetryMaximumDelay.Ticks,
                    _options.RetryInitialDelay.Ticks * multiplier);
            var epochBytes = _epoch.ToByteArray();
            var jitterPercent = 90 + (epochBytes[attempt % epochBytes.Length] + attempt) % 21;
            var jitteredTicks = Math.Min(
                _options.RetryMaximumDelay.Ticks,
                baseTicks * jitterPercent / 100);
            return TimeSpan.FromTicks(Math.Max(1, jitteredTicks));
        }

        private void ReportFault(Exception exception)
        {
            if (Interlocked.Exchange(ref _faultReported, 1) == 0)
            {
                _store.FenceRuntimeGeneration(_epoch, _fenceToken);
                _faulted(exception);
            }
        }
    }
}
