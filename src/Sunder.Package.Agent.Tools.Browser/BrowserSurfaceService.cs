using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Browser;

// The package App consumes this private service; no web document receives a reference.
[SunderService(Key = "browser-surface", ContractId = "younics.ai.agent.tools.browser.surface", ServiceId = "browser-surface")]
[SunderServiceProvider(ProviderId = "browser.surface", Audience = SunderServiceAudience.Owner)]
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

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask<SunderContent?> ReadFrameAsync(BrowserViewTarget target, string? previousHash,
        SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return new(tabs.ReadFrameAsync(target, previousHash, token));
    }

    public ValueTask SendInputAsync(BrowserViewInput input, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return new(tabs.SendViewInputAsync(input, token));
    }

    private static void RequireOwner(SunderRpcInvocationContext context)
    {
        if (context.CallerPackageId != "younics.ai.agent.tools.browser")
            throw new UnauthorizedAccessException("This surface is reserved for the Browser package view.");
    }
}
