using PuppeteerSharp;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Browser;

// The package App consumes this private service; no web document receives a reference.
[SunderService(Key = "browser-surface", ContractId = "younics.ai.agent.tools.browser.surface", ServiceId = "browser-surface")]
[SunderServiceProvider(ProviderId = "browser.surface", Audience = SunderServiceAudience.Owner)]
[SunderServiceError("browser.surface.unavailable")]
internal sealed partial class BrowserSurfaceService(BrowserTabs tabs)
{
    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask<IReadOnlyList<BrowserViewTab>> ListTabsAsync(SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return new(tabs.ListViewTabsAsync(token));
    }

    [SunderMethod(TimeoutSeconds = 15, Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask<BrowserPanelRequest?> WaitForPanelAsync(Guid? after, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return new(tabs.WaitForPanelAsync(after, token));
    }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["browser.surface.unavailable"])]
    public async ValueTask<SunderContent?> ReadFrameAsync(BrowserViewTarget target, string? previousHash,
        SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        try { return await tabs.ReadFrameAsync(target, previousHash, token); }
        catch (Exception error) when (IsTabFailure(error)) { throw Unavailable(token); }
    }

    [SunderMethod(Errors = ["browser.surface.unavailable"])]
    public async ValueTask<BrowserViewTarget> OpenLinkAsync(string url, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        try { return await tabs.OpenLinkAsync(url, token); }
        catch (Exception error) when (IsTabFailure(error) || error is ArgumentException or InvalidOperationException or ProcessException)
        {
            throw Unavailable(token);
        }
    }

    [SunderMethod(Errors = ["browser.surface.unavailable"])]
    public async ValueTask SendInputAsync(BrowserViewInput input, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        try { await tabs.SendViewInputAsync(input, token); }
        catch (Exception error) when (IsTabFailure(error)) { throw Unavailable(token); }
    }

    // The selected tab can change between listing it and acquiring its action
    // lock. Reject that request without faulting the provider or retargeting input.
    private static bool IsTabFailure(Exception error)
        => error is BrowserTabUnavailableException or PuppeteerException or TimeoutException;

    private static SunderRpcException Unavailable(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Driver diagnostics can contain page contents and user input.
        return new(new(SunderRpcErrorKind.Domain, "browser.surface.unavailable",
            "The browser could not confirm this operation on the displayed page."));
    }

    private static void RequireOwner(SunderRpcInvocationContext context)
    {
        if (context.CallerPackageId != "younics.ai.agent.tools.browser")
            throw new UnauthorizedAccessException("This surface is reserved for the Browser package view.");
    }
}
