using Sunder.Package.Agent.Services;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentBackgroundWorkServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceOwnedWorkStartsOutsideCallerExecutionContext(bool queued)
    {
        var ambient = new AsyncLocal<string?> { Value = "bootstrap-rpc-deadline-and-depth" };
        await using var service = new AgentBackgroundWorkService();
        await service.StartAsync();
        ambient.Value = "request-rpc-deadline-and-depth";
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> Work(CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            observed.TrySetResult(ambient.Value);
            return 1;
        }
        if (queued) Assert.True(service.TryQueue(async token => { await Work(token); }));
        else await service.RunOwnedAsync(Work);
        Assert.Null(await observed.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("request-rpc-deadline-and-depth", ambient.Value);
    }

    [Fact]
    public async Task StopAsync_WaitsForOwnedWorkRegisteredBeforeDelegateStarts()
    {
        await using var service = new AgentBackgroundWorkService();
        await service.StartAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owned = Task.Run(() => service.RunOwnedAsync(_ =>
        {
            entered.Set();
            release.Wait();
            return Task.FromResult(42);
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        var stop = service.StopAsync();
        await Task.Delay(50);

        Assert.False(stop.IsCompleted);
        release.Set();
        Assert.Equal(42, await owned);
        await stop.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SignalledStop_CancelledWaiterCannotReleaseCallbacksOrRestartTheQueue()
    {
        await using var service = new AgentBackgroundWorkService();
        await service.StartAsync();
        var timeout = TimeSpan.FromSeconds(10);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var waiter = new CancellationTokenSource();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(service.TryQueue(token =>
        {
            started.SetResult(token);
            return Task.CompletedTask;
        }));
        var token = await started.Task.WaitAsync(timeout);
        using var registration = token.Register(() =>
        {
            entered.SetResult();
            if (!release.Wait(timeout)) throw new TimeoutException("Cancellation callback was never released.");
        });
        try
        {
            service.SignalStop();
            await entered.Task.WaitAsync(timeout);
            Assert.False(service.TryQueue(_ => Task.CompletedTask));
            var first = service.StopAsync(waiter.Token);
            waiter.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(timeout));
            var drain = service.StopAsync();
            Assert.False(drain.IsCompleted);
            Assert.Same(drain, service.StopAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync());
            release.Set();
            await drain.WaitAsync(timeout);
        }
        finally { release.Set(); }

        await service.StartAsync();
        Assert.True(service.IsRunning);
        Assert.True(await service.RunOwnedAsync(current => Task.FromResult(!current.IsCancellationRequested && current != token)));
    }

    [Fact]
    public async Task StopAsync_CancelsOwnedWorkAndWaitsForItsCleanup()
    {
        await using var service = new AgentBackgroundWorkService();
        await service.StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owned = service.RunOwnedAsync<int>(async cancellationToken =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 1;
            }
            finally
            {
                cleaned.TrySetResult();
            }
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(cleaned.Task.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owned);
    }
}
