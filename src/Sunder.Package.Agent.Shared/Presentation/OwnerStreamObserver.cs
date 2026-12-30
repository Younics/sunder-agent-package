using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Shared.Presentation;

internal interface IOwnerStreamAvailability
{
    bool IsOwnerStreamAvailable { get; }
    event Action<bool>? OwnerStreamAvailabilityChanged;
}

internal sealed class OwnerStreamObserver
{
    private static readonly TimeSpan MinimumRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(5);
    private readonly Action<Exception, TimeSpan>? _retrying;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<double> _nextJitter;
    private readonly TaskCompletionSource _initialObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _startupLock = new();
    private Task? _startup;
    private int _isAvailable;

    internal OwnerStreamObserver(Action<Exception, TimeSpan>? retrying = null)
        : this(
            retrying,
            static (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
            static () => Random.Shared.NextDouble())
    {
    }

    internal OwnerStreamObserver(
        Action<Exception, TimeSpan>? retrying,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Func<double> nextJitter)
    {
        _retrying = retrying;
        _delayAsync = delayAsync ?? throw new ArgumentNullException(nameof(delayAsync));
        _nextJitter = nextJitter ?? throw new ArgumentNullException(nameof(nextJitter));
    }

    internal bool IsAvailable => Volatile.Read(ref _isAvailable) != 0;

    internal event Action<bool>? AvailabilityChanged;

    // Each protocol decides when its initial notifications have been delivered.
    // Availability alone does not mean the Worker has finished replaying changes.
    internal bool InitialObservationCompleted => _initialObservation.Task.IsCompleted;

    internal bool TryCompleteInitialObservation() => _initialObservation.TrySetResult();

    internal async Task WaitForInitialObservationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _initialObservation.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The first read can proceed. A late connection must refresh that snapshot.
            TryCompleteInitialObservation();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal Task Completion { get; private set; } = Task.CompletedTask;

    // Register startup before yielding. Neither subscription nor shutdown may
    // depend on a UI dispatcher that has already stopped processing callbacks.
    internal Task InitializeAsync(PresentationTaskScope lifetime,
        Func<Action, CancellationToken, Task> observeOnceAsync, CancellationToken cancellationToken,
        bool reportUnhandledFailure = false, bool waitForReplay = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_startupLock)
        {
            ObjectDisposedException.ThrowIf(lifetime.CancellationToken.IsCancellationRequested, this);
            _startup ??= lifetime.RunAsync(async activation =>
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                Task Observe(CancellationToken token) => RunAsync(observeOnceAsync, token);
                Completion = reportUnhandledFailure ? lifetime.Track(Observe) : lifetime.RunAsync(Observe);
                if (waitForReplay) await WaitForInitialObservationAsync(activation).ConfigureAwait(false);
            });
            // Cancelling navigation releases this caller. Another view can still
            // use the same subscription and the same initial replay deadline.
            return _startup.WaitAsync(cancellationToken);
        }
    }

    internal async ValueTask DrainAsync(PresentationTaskScope lifetime)
    {
        await lifetime.DisposeAsync().ConfigureAwait(false);
        await Completion.ConfigureAwait(false);
    }

    internal async Task RunAsync(
        Func<Action, CancellationToken, Task> observeOnceAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observeOnceAsync);
        var consecutiveFailures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Exception failure;
                try
                {
                    await observeOnceAsync(MarkAvailable, cancellationToken).ConfigureAwait(false);
                    failure = new EndOfStreamException("The owner change stream ended.");
                }
                catch (Exception exception) when (!PresentationExceptionPolicy.IsFatal(exception))
                {
                    failure = exception;
                }

                SetAvailability(false);
                // Release initial reads before retry backoff, including on a clean stream exit.
                TryCompleteInitialObservation();
                if (cancellationToken.IsCancellationRequested) return;

                // Quit can close App admission well before this gateway is disposed.
                // A replacement Runtime session cannot reopen this App activation.
                if (failure is SunderRpcException { IsAppStopping: true }) return;

                var retryDelay = CalculateRetryDelay(consecutiveFailures++, _nextJitter());
                try
                {
                    await _delayAsync(retryDelay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (cancellationToken.IsCancellationRequested) return;
                try
                {
                    _retrying?.Invoke(failure, retryDelay);
                }
                catch (Exception exception) when (!PresentationExceptionPolicy.IsFatal(exception))
                {
                    // A logging sink failure must not disable owner observation.
                }

                void MarkAvailable()
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    consecutiveFailures = 0;
                    SetAvailability(true);
                }
            }
        }
        finally
        {
            SetAvailability(false);
            TryCompleteInitialObservation();
        }
    }

    internal static TimeSpan CalculateRetryDelay(int consecutiveFailures, double jitter)
    {
        var exponent = Math.Clamp(consecutiveFailures, 0, 4);
        var baseMilliseconds = MinimumRetryDelay.TotalMilliseconds * (1 << exponent);
        var jitterFactor = 0.8 + (Math.Clamp(jitter, 0, 1) * 0.4);
        return TimeSpan.FromMilliseconds(Math.Min(
            MaximumRetryDelay.TotalMilliseconds,
            baseMilliseconds * jitterFactor));
    }

    private void SetAvailability(bool available)
    {
        var value = available ? 1 : 0;
        if (Interlocked.Exchange(ref _isAvailable, value) != value)
        {
            var handlers = AvailabilityChanged;
            if (handlers is null)
            {
                return;
            }

            foreach (Action<bool> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(available);
                }
                catch (Exception exception) when (!PresentationExceptionPolicy.IsFatal(exception))
                {
                    // Availability listeners are independent presentation hints.
                }
            }
        }
    }
}
