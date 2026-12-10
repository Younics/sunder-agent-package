using Sunder.Generated.Packages.Younics_Ai_Agent_Tools_Browser_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Browser;

[SunderPackageCodeRole(SunderPackageCodeRole.App)]
internal sealed class BrowserPanelOpener(IBrowserSurfaceService surface, IPackageShellViewService shell)
    : IPackageAppActivationService, IAsyncDisposable
{
    private CancellationTokenSource? _activation;
    private Task _watch = Task.CompletedTask;

    public void Start(CancellationToken activationCancellationToken)
    {
        if (_activation is not null) return;
        _activation = CancellationTokenSource.CreateLinkedTokenSource(activationCancellationToken);
        _watch = WatchAsync(_activation.Token);
    }

    private async Task WatchAsync(CancellationToken token)
    {
        Guid? after = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var request = await surface.WaitForPanelAsync(after, token).ConfigureAwait(false);
                    if (request is null) continue;
                    await shell.OpenViewPanelAsync(BrowserView.ViewId, new Dictionary<string, string?>
                    {
                        ["sessionId"] = request.SessionId.ToString("D"), ["tabId"] = request.TabId.ToString("D"),
                    }, token).ConfigureAwait(false);
                    after = request.RequestId;
                }
                catch (SunderRpcException) when (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SunderRpcException) when (token.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_activation is null) return;
        await _activation.CancelAsync().ConfigureAwait(false);
        await _watch.ConfigureAwait(false);
        _activation.Dispose();
        _activation = null;
    }
}
