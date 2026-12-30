extern alias BuilderApp;

using BuilderApp::Sunder.Package.Agent.Shared.PackageViews;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class ViewPollingTests
{
    [Fact]
    public async Task ParkedPollWaitsForPaintButManualRefreshAndRetirementDoNot()
    {
        using var stop = new CancellationTokenSource();
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<double>? paint = null;
        Task Poll() => ViewPolling.WaitAsync(refresh, TimeSpan.Zero, stop.Token, frame => paint = frame);

        var parked = Poll();
        Assert.False(parked.IsCompleted);
        Assert.NotNull(paint);
        paint(0);
        await parked.WaitAsync(TimeSpan.FromSeconds(2));

        refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = Poll();
        var lateFrame = paint;
        Assert.NotNull(lateFrame);
        refresh.SetResult();
        await manual.WaitAsync(TimeSpan.FromSeconds(2));

        refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = Poll();
        lateFrame(0);
        Assert.False(closing.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
