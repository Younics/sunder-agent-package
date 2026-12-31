using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Browser;

// The portable target selects only observe-tabs and stop-action. The native
// request stream and its replies stay on the Desktop that owns the documents.
[SunderService(Key = "browser-surface", ContractId = "younics.ai.agent.tools.browser.surface", ServiceId = "browser-surface")]
[SunderServiceProvider(ProviderId = "browser.surface", Audience = SunderServiceAudience.Owner)]
[SunderServiceError("browser.surface.unavailable")]
internal sealed partial class BrowserSurfaceService(BrowserTabs tabs)
{
    public IAsyncEnumerable<BrowserTabSnapshot> ObserveTabsAsync(SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return tabs.ObserveAsync(token);
    }

    [SunderMethod(Errors = ["browser.surface.unavailable"])]
    public ValueTask<bool> StopActionAsync(BrowserViewTarget target, Guid actionId, SunderRpcInvocationContext context,
        CancellationToken token = default)
    {
        RequireOwner(context);
        token.ThrowIfCancellationRequested();
        try { return ValueTask.FromResult(tabs.StopAction(target, actionId)); }
        catch (InvalidOperationException) { throw Unavailable(); }
    }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask<IReadOnlyList<BrowserViewTab>> ListTabsAsync(SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return ValueTask.FromResult(tabs.ListViewTabs());
    }

    [SunderMethod(Errors = ["browser.surface.unavailable"])]
    public IAsyncEnumerable<BrowserRequest> WatchAsync(Guid connectionId, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        return tabs.WatchAsync(connectionId, token);
    }

    [SunderMethod(Errors = ["browser.surface.unavailable"])]
    public ValueTask<SunderContent> ReadPreviewAsync(Guid connectionId, Guid requestId, SunderRpcInvocationContext context,
        CancellationToken token = default)
    {
        RequireOwner(context);
        var preview = tabs.Preview(connectionId, requestId) ?? throw Unavailable();
        return ValueTask.FromResult(BrowserContent.Encode(preview));
    }

    [SunderMethod(Errors = ["browser.surface.unavailable"])]
    public async ValueTask<bool> CompleteAsync(Guid connectionId, SunderContent result, SunderRpcInvocationContext context,
        CancellationToken token = default)
    {
        RequireOwner(context);
        try { return tabs.Complete(connectionId, await BrowserContent.ReadAsync<BrowserReply>(result, token)); }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException)
        { throw Unavailable(); }
    }

    [SunderMethod]
    public ValueTask<bool> ReportAsync(Guid connectionId, BrowserViewTab tab, bool closed, SunderRpcInvocationContext context,
        CancellationToken token = default)
    {
        RequireOwner(context);
        return ValueTask.FromResult(tabs.Report(connectionId, tab, closed));
    }

    [SunderMethod(TimeoutSeconds = 45, Errors = ["browser.surface.unavailable"])]
    public async ValueTask<BrowserViewTarget> OpenLinkAsync(string url, SunderRpcInvocationContext context, CancellationToken token = default)
    {
        RequireOwner(context);
        try { return await tabs.OpenLinkAsync(url, token); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or TimeoutException)
        {
            token.ThrowIfCancellationRequested();
            throw Unavailable();
        }
    }

    internal static SunderRpcException Unavailable() => new(new(SunderRpcErrorKind.Domain, "browser.surface.unavailable",
        "The browser could not confirm this operation on the displayed page."));

    private static void RequireOwner(SunderRpcInvocationContext context)
    {
        if (context.CallerPackageId != "younics.ai.agent.tools.browser")
            throw new UnauthorizedAccessException("This surface is reserved for the Browser package view.");
    }
}
