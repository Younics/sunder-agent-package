extern alias SubagentsPackage;

using Sunder.Sdk.Rpc;
using OwnerStreamObserver = SubagentsPackage::Sunder.Package.Agent.Shared.Presentation.OwnerStreamObserver;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class OwnerStreamObserverTests
{
    [Fact]
    public void RetryDelay_IsBoundedExponentialAndJittered()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(200), OwnerStreamObserver.CalculateRetryDelay(0, 0));
        Assert.Equal(TimeSpan.FromMilliseconds(300), OwnerStreamObserver.CalculateRetryDelay(0, 1));
        Assert.Equal(TimeSpan.FromMilliseconds(500), OwnerStreamObserver.CalculateRetryDelay(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(4), OwnerStreamObserver.CalculateRetryDelay(4, 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(4800), OwnerStreamObserver.CalculateRetryDelay(100, 1));
    }

    [Fact]
    public async Task RunAsync_ReportsAvailabilityRetriesAndShutdown()
    {
        var retry = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var availability = new List<bool>();
        var attempts = 0;
        using var cancellation = new CancellationTokenSource();
        var observer = new OwnerStreamObserver(
            (_, delay) => retry.TrySetResult(delay),
            static (_, _) => Task.CompletedTask,
            static () => 0.5);
        observer.AvailabilityChanged += static _ => throw new InvalidOperationException(
            "Injected availability listener failure.");
        observer.AvailabilityChanged += availability.Add;

        var observation = observer.RunAsync(async (markAvailable, token) =>
        {
            markAvailable();
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new IOException("Injected provider retirement.");
            }

            secondConnection.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, cancellation.Token);

        Assert.Equal(TimeSpan.FromMilliseconds(250), await retry.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        await secondConnection.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(observer.IsAvailable);

        cancellation.Cancel();
        await observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(observer.IsAvailable);
        Assert.Equal([true, false, true, false], availability);
    }

    [Fact]
    public async Task RunAsync_AlreadyStoppedDoesNotSubscribe()
    {
        var attempts = 0;
        var observer = new OwnerStreamObserver();
        await observer.RunAsync((_, _) =>
        {
            attempts++;
            return Task.CompletedTask;
        }, new CancellationToken(canceled: true));
        Assert.Equal(0, attempts);
        Assert.False(observer.TryCompleteInitialObservation());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialObservation_EndsBeforeBackoffAndCannotConsumeReconnect(bool cleanEnd)
    {
        using var stop = new CancellationTokenSource();
        var backoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new OwnerStreamObserver(
            null,
            (_, token) => backoff.Task.WaitAsync(token),
            static () => 0.5);
        var attempts = 0;
        var consumed = true;
        var observation = observer.RunAsync((ready, _) =>
        {
            if (++attempts == 1)
                return cleanEnd ? Task.CompletedTask : Task.FromException(new IOException("Offline."));
            ready();
            consumed = observer.TryCompleteInitialObservation();
            stop.Cancel();
            return Task.CompletedTask;
        }, stop.Token);

        Assert.Equal(1, attempts);
        Assert.True(observer.WaitForInitialObservationAsync(stop.Token).IsCompletedSuccessfully);
        Assert.False(observer.IsAvailable);
        backoff.SetResult();
        await observation.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, attempts);
        Assert.False(consumed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_RetirementBeforeReconnectDoesNotReportARetry(bool stopDuringBackoff)
    {
        using var stop = new CancellationTokenSource();
        var attempts = 0;
        var warnings = 0;
        var waits = 0;
        var observer = new OwnerStreamObserver(
            (_, _) => warnings++,
            (_, _) =>
            {
                waits++;
                stop.Cancel();
                // The delay can also win the race with cancellation.
                return Task.CompletedTask;
            },
            static () => 0.5);
        await observer.RunAsync((ready, _) =>
        {
            attempts++;
            ready();
            if (!stopDuringBackoff) stop.Cancel();
            return Task.FromException(new ObjectDisposedException("connection"));
        }, stop.Token);

        Assert.Equal(1, attempts);
        Assert.Equal(stopDuringBackoff ? 1 : 0, waits);
        Assert.Equal(0, warnings);
        Assert.False(observer.IsAvailable);
    }

    [Fact]
    public async Task RunAsync_AppAdmissionClosedBeforeDisposalEndsObservationWithoutBackoff()
    {
        var availability = new List<bool>();
        var waits = 0;
        var attempts = 0;
        var warnings = 0;
        using var owner = new CancellationTokenSource();
        var observer = new OwnerStreamObserver(
            (_, _) => warnings++,
            (_, _) => { waits++; return Task.CompletedTask; },
            static () => 0.5);
        observer.AvailabilityChanged += availability.Add;

        await observer.RunAsync((ready, _) =>
        {
            ready();
            if (++attempts > 1) owner.Cancel();
            return Task.FromException(new SunderRpcException(new(
                SunderRpcErrorKind.Unavailable, "rpc.app.stopping", "Admission closed.",
                SunderRpcDispatchState.NotDispatched, SunderRpcRetrySafety.Unsafe)));
        }, owner.Token);

        Assert.Equal((1, 0, 0), (attempts, waits, warnings));
        Assert.False(owner.IsCancellationRequested);
        Assert.False(observer.IsAvailable);
        Assert.Equal([true, false], availability);
    }

    [Theory]
    [InlineData("rpc.app-session.retired", SunderRpcDispatchState.NotDispatched, SunderRpcRetrySafety.Unsafe)]
    [InlineData("rpc.app.stopping", SunderRpcDispatchState.PossiblyDispatched, SunderRpcRetrySafety.Unsafe)]
    [InlineData("rpc.app.stopping", SunderRpcDispatchState.NotDispatched, SunderRpcRetrySafety.Safe)]
    public async Task RunAsync_ReplaceableSessionOrDifferentFailureStillReconnects(
        string code, SunderRpcDispatchState dispatch, SunderRpcRetrySafety safety)
    {
        using var owner = new CancellationTokenSource();
        var failure = new SunderRpcException(new(SunderRpcErrorKind.Unavailable, code, "Unavailable.", dispatch, safety));
        var retries = new List<Exception>();
        var attempts = 0;
        var observer = new OwnerStreamObserver(
            (error, _) => retries.Add(error), static (_, _) => Task.CompletedTask, static () => 0.5);
        await observer.RunAsync((ready, _) =>
        {
            if (++attempts == 1) return Task.FromException(failure);
            ready();
            owner.Cancel();
            return Task.CompletedTask;
        }, owner.Token);

        Assert.Equal(2, attempts);
        Assert.Same(failure, Assert.Single(retries));
        Assert.False(observer.IsAvailable);
    }

    [Fact]
    public async Task RunAsync_DoesNotConvertFatalFailureIntoRetry()
    {
        var retryCount = 0;
        var observer = new OwnerStreamObserver(
            (_, _) => retryCount++,
            static (_, _) => Task.CompletedTask,
            static () => 0.5);

        await Assert.ThrowsAsync<OutOfMemoryException>(() => observer.RunAsync(
            static (_, _) => Task.FromException(new OutOfMemoryException("Injected fatal failure.")),
            CancellationToken.None));

        Assert.Equal(0, retryCount);
        Assert.False(observer.IsAvailable);
    }
}
