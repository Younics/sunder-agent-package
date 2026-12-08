extern alias BrowserWorker;
extern alias LocalWorker;

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BrowserWorker::Sunder.Package.Agent.Tools.Browser;
using LocalWorker::Sunder.Package.Agent.Execution.Local;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Rpc;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class BrowserToolTests
{
    [Theory]
    [InlineData("""{"action":"open","url":"file:///example"}""")]
    [InlineData("""{"action":"open","url":"https://user:secret@example.org"}""")]
    [InlineData("""{"action":"preview","path":"index.html","assets":["../outside.js"]}""")]
    [InlineData("""{"action":"preview","path":"index.html","assets":["index.html"]}""")]
    [InlineData("""{"action":"tabs","tabId":"00000000-0000-0000-0000-000000000001"}""")]
    [InlineData("""{"action":"read"}""")]
    [InlineData("""{"action":"tabs","action":"open"}""")]
    [InlineData("""{"action":"tabs","Action":"tabs"}""")]
    public async Task InvalidArgumentsAreRejectedBeforeBrowserOrFileAccess(string json)
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        var error = await fixture.Source.ValidateArgumentsAsync(new("browser", json));
        Assert.Equal("browser-arguments-invalid", error?.ErrorCode);
    }

    [Fact]
    public async Task PreviewRequiresEveryApprovedFileAndRejectsAReplacedAsset()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "index.html"), "<title>Before</title>");
        var asset = Path.Combine(fixture.Root, "room.js");
        await File.WriteAllTextAsync(asset, "/* approved */");
        var (context, request, permission) = await fixture.PlanAsync(new { action = "preview", path = "index.html", assets = new[] { "room.js" } });
        Assert.Equal(2, permission.ResourceClaims.Count);
        Assert.Equal(new[] { 0, 1 }, permission.ResourceClaims.Select(claim => claim.ResourceIndex));
        var incomplete = await fixture.Source.ExecuteAsync(context with { ApprovedResourceClaims = [permission.ResourceClaims[0]] }, request);
        Assert.True(incomplete.IsError);
        await File.WriteAllTextAsync(asset + ".new", "/* unapproved */");
        File.Move(asset + ".new", asset, overwrite: true);
        var replaced = await fixture.Source.ExecuteAsync(context, request);
        Assert.True(replaced.IsError);
        Assert.DoesNotContain("unapproved", replaced.Content, StringComparison.Ordinal);
        Assert.Null(replaced.StructuredPayloadJson);
        var tabs = await fixture.InvokeAsync(new { action = "tabs" });
        Assert.Equal("[]", tabs.Content);
    }

    [DesktopBrowserFact]
    public async Task DesktopTabStaysVisibleAddressableAndSessionOwned()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "index.html"), """
            <!doctype html><title>Preview</title><input id="name"><button id="choose">Choose</button>
            <p id="status">Waiting</p><script src="action.js"></script>
            """);
        // A small complete asset may still span more than a tool read's default line window.
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "action.js"), new string('\n', 2001) + """
            document.querySelector('#choose').onclick = () => {
              document.querySelector('#status').textContent = 'Selected ' + document.querySelector('#name').value;
              console.log('button completed');
            };
            """);
        var preview = await fixture.InvokeAsync(new { action = "preview", path = "index.html", assets = new[] { "action.js" } });
        var tabId = BrowserFixture.TabId(preview);
        await fixture.InvokeAsync(new { action = "show", tabId });
        await fixture.InvokeAsync(new { action = "viewport", tabId, width = 390, height = 700 });
        await fixture.InvokeAsync(new { action = "fill", tabId, selector = "#name", text = "Mallow" });
        var clicked = await fixture.InvokeAsync(new { action = "click", tabId, selector = "#choose" });
        Assert.Equal(tabId, BrowserFixture.TabId(clicked));
        Assert.Contains("Selected Mallow", clicked.Content);
        Assert.Contains("button completed", (await fixture.InvokeAsync(new { action = "logs", tabId })).Content);
        var capture = await fixture.InvokeAsync(new { action = "screenshot", tabId });
        using var image = JsonDocument.Parse(capture.StructuredPayloadJson!);
        Assert.Equal("sunder.tool-image.v1", image.RootElement.GetProperty("type").GetString());
        Assert.NotEmpty(image.RootElement.GetProperty("bytes").GetBytesFromBase64());
        var (context, request, _) = await fixture.PlanAsync(new { action = "read", tabId });
        var other = await fixture.Source.ExecuteAsync(context with { SessionId = Guid.NewGuid() }, request);
        Assert.True(other.IsError);
        Assert.DoesNotContain("Mallow", other.Content);
        await fixture.InvokeAsync(new { action = "reload", tabId });
        var stale = await fixture.Source.ExecuteAsync(context, request);
        Assert.True(stale.IsError);
        Assert.DoesNotContain("Waiting", stale.Content);
        await fixture.Cleaner.DeleteSessionAsync(context.SessionId!.Value);
        Assert.Equal("[]", (await fixture.InvokeAsync(new { action = "tabs" })).Content);
    }

    [DesktopBrowserFact]
    public async Task CancellingNavigationClosesOnlyItsOwnTab()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "index.html"), "<title>Keep this tab</title>");
        var keep = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "index.html" }));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/waiting";
        var (context, request, _) = await fixture.PlanAsync(new { action = "open", url });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = new CancellationTokenSource();
        var opening = fixture.Source.ExecuteAsync(context, request, stop.Token).AsTask();
        using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
        // Wait for the request, then leave the response pending while the caller stops.
        Assert.Equal(1, await connection.GetStream().ReadAsync(new byte[1], deadline.Token));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));

        using var list = JsonDocument.Parse((await fixture.InvokeAsync(new { action = "tabs" })).Content!);
        Assert.Equal(keep, Assert.Single(list.RootElement.EnumerateArray()).GetProperty("tabId").GetGuid());
        Assert.Contains("Keep this tab", (await fixture.InvokeAsync(new { action = "read", tabId = keep })).Content);
    }
}

internal sealed class DesktopBrowserFactAttribute : FactAttribute
{
    public DesktopBrowserFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SUNDER_BROWSER_DESKTOP_TESTS") != "1")
            Skip = "Requires installed Chrome or Chromium. Set SUNDER_BROWSER_DESKTOP_TESTS=1 to run.";
    }
}

internal sealed class BrowserFixture : IAsyncDisposable
{
    private const string BrowserPackage = "younics.ai.agent.tools.browser";
    private const string LocalPackage = "younics.ai.agent.execution.local";
    private readonly TemporaryDirectory _temp = TemporaryDirectory.Create("sunder-browser-tests");
    private readonly RegressionTestExtensionCatalog _catalog = new(workerStyleProviderBoundary: true);
    private readonly IAsyncDisposable _worker;
    private readonly LocalExecutionTarget _local;
    private readonly Guid _session = Guid.NewGuid();
    private readonly Guid _run = Guid.NewGuid();
    internal AgentServices.IToolSourceService Source { get; private set; } = null!;
    internal AgentServices.ISessionCleanerService Cleaner { get; private set; } = null!;
    internal string Root => _temp.Path;
    internal ISunderRpcClient ViewRpc => _catalog.RpcForCaller(BrowserPackage);
    internal Guid SessionId => _session;

    private BrowserFixture()
    {
        var localContext = new TestPackageContext(LocalPackage, Root);
        _local = new LocalExecutionTarget(localContext, new(localContext), new(localContext));
        _catalog.AddProvider(RegressionTestBindings.ExecutionTargets, _local, LocalPackage);
        var graph = GeneratedPackageCompositionFixture.CreateGeneratedWorker(typeof(BrowserToolSource).Assembly,
            new TestPackageContext(BrowserPackage, Root, version: "0.1.0"), _catalog.RpcForCaller(BrowserPackage));
        _worker = graph.Lifetime;
        foreach (var registration in graph.Options.Providers)
        {
            if (registration.ProviderId == "browser.surface")
                _catalog.AddPackagedProvider(BrowserPackage, "0.1.0", SunderRpcContractDescriptor.Parse(
                    File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "browser-surface.rpc.json"))), registration);
            else _catalog.AddGeneratedProvider(BrowserPackage, registration.Handler, registration);
        }
    }

    internal static async Task<BrowserFixture> CreateAsync()
    {
        var fixture = new BrowserFixture();
        try
        {
            fixture.Source = (await fixture._catalog.GetRequiredProviderAsync(fixture._catalog.ToolSources)).Service;
            fixture.Cleaner = (await fixture._catalog.GetRequiredProviderAsync(fixture._catalog.SessionCleaners)).Service;
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    internal async Task<(AgentToolExecutionContext Context, AgentToolRequest Request, AgentPermissionRequest Permission)> PlanAsync(object args)
    {
        const string workspaceId = "preview-workspace";
        var target = await _catalog.GetRequiredProviderAsync(_catalog.ExecutionTargets);
        var workspace = new AgentWorkspaceRecord(workspaceId, "Preview", null, default, default,
            [new("path", workspaceId, Root, true, 0, default, default)]);
        var binding = new AgentWorkspaceBindingRecord("local-binding", workspaceId, RegressionTestBindings.ExecutionTargets,
            "local", "primary-execution-target", true, 0, default, default);
        var call = Guid.NewGuid().ToString("N");
        var context = new AgentToolExecutionContext(_session, "browser-user", workspace, binding, RunId: _run, RunRevision: 1, ToolCallId: call)
        {
            ResourceOperation = new(_run, 1, call, "", -1, "workspace-generation", "binding-generation", BrowserPackage, LocalPackage, "activation"),
            ExecutionTarget = target.Reference,
            ExecutionTargetConfigurationGeneration = await target.Service.ConfigurationGenerationAsync(new(_session, "browser-user", workspace, binding)),
        };
        var request = new AgentToolRequest("browser", JsonSerializer.Serialize(args));
        Assert.Null(await Source.ValidateArgumentsAsync(request));
        var permission = Assert.IsType<AgentPermissionRequest>(await Source.PermissionAsync(context, request));
        return (context with { ApprovedResourceClaims = permission.ResourceClaims, ApprovedResourceReferences = permission.ResourceReferences }, request, permission);
    }

    internal async Task<AgentToolResult> InvokeAsync(object args)
    {
        var (context, request, _) = await PlanAsync(args);
        var result = await Source.ExecuteAsync(context, request);
        Assert.False(result.IsError, result.Content);
        return result;
    }

    internal static Guid TabId(AgentToolResult result)
    {
        using var snapshot = JsonDocument.Parse(result.Content!);
        return snapshot.RootElement.GetProperty("tab").GetProperty("tabId").GetGuid();
    }

    public async ValueTask DisposeAsync()
    {
        await _worker.DisposeAsync();
        _local.Dispose();
        await _catalog.DisposeAsync();
        _temp.Dispose();
    }
}
