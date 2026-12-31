extern alias BrowserWorker;
extern alias LocalWorker;

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Controls;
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
    [InlineData("""{"action":"open","url":"https://user:secret@example.org"}""")]
    [InlineData("""{"action":"preview","path":"index.html","assets":["../outside.js"]}""")]
    [InlineData("""{"action":"preview","path":"index.html","assets":["index.html"]}""")]
    [InlineData("""{"action":"preview","path":"pages/index.html","assets":["pages/index.html"],"assetPathBase":"workspace"}""")]
    [InlineData("""{"action":"preview","path":"pages/index.html","assets":["pages-other/style.css"],"assetPathBase":"workspace"}""")]
    [InlineData("""{"action":"preview","path":"index.html","assetPathBase":"unknown"}""")]
    [InlineData("""{"action":"tabs","assetPathBase":"workspace"}""")]
    [InlineData("""{"action":"tabs","tabId":"00000000-0000-0000-0000-000000000001"}""")]
    [InlineData("""{"action":"read"}""")]
    [InlineData("""{"action":"press","tabId":"00000000-0000-0000-0000-000000000001"}""")]
    [InlineData("""{"action":"press","tabId":"00000000-0000-0000-0000-000000000001","key":"Meta+Tab"}""")]
    [InlineData("""{"action":"press","tabId":"00000000-0000-0000-0000-000000000001","key":"a","keys":["b"]}""")]
    [InlineData("""{"action":"press","tabId":"00000000-0000-0000-0000-000000000001","keys":["a",null]}""")]
    [InlineData("""{"action":"press","tabId":"00000000-0000-0000-0000-000000000001","keys":["a","b","c","d","e","f","g","h","i","j","k","l","m","n","o","p","q"]}""")]
    [InlineData("""{"action":"read","tabId":"00000000-0000-0000-0000-000000000001","key":"ArrowDown"}""")]
    [InlineData("""{"action":"tabs","action":"open"}""")]
    [InlineData("""{"action":"tabs","Action":"tabs"}""")]
    public async Task InvalidArgumentsAreRejectedBeforeBrowserOrFileAccess(string json)
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        var error = await fixture.Source.ValidateArgumentsAsync(new("browser", json));
        Assert.Equal("browser-arguments-invalid", error?.ErrorCode);
    }

    [Fact]
    public async Task FileUrlPointsToWorkspacePreview()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        var error = await fixture.Source.ValidateArgumentsAsync(new("browser", """{"action":"open","url":"file:///example.html"}"""));
        Assert.Equal("browser-arguments-invalid", error?.ErrorCode);
        Assert.Contains("Use preview", error?.Content);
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

    [Fact]
    public async Task PreviewWithTheWrongAssetBaseIsDeniedWithoutLosingTheProvider()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        var pages = Directory.CreateDirectory(Path.Combine(fixture.Root, "spike/rapids")).FullName;
        await File.WriteAllTextAsync(Path.Combine(pages, "index.html"), "<title>Rapids</title>");
        await File.WriteAllTextAsync(Path.Combine(pages, "rapids.css"), "body { color: black; }");

        var args = new { action = "preview", path = "spike/rapids/index.html", assets = new[] { "spike/rapids/rapids.css" } };
        var denied = await fixture.PlanAsync(args);
        Assert.Empty(denied.Permission.ActionId);
        Assert.Empty(denied.Permission.ResourceClaims);
        Assert.Empty(denied.Permission.ResourceReferences);
        Assert.Empty(denied.Permission.ResourceCapabilities);
        Assert.Contains("assetPathBase", denied.Permission.Summary);
        Assert.True((await fixture.Source.ExecuteAsync(denied.Context, denied.Request)).IsError);

        var corrected = await fixture.PlanAsync(new { args.action, args.path, args.assets, assetPathBase = "workspace" });
        Assert.Equal("browser.use", corrected.Permission.ActionId);
        Assert.Equal(new[] { 0, 1 }, corrected.Permission.ResourceClaims.Select(claim => claim.ResourceIndex));
        Assert.Equal("[]", (await fixture.InvokeAsync(new { action = "tabs" })).Content);
    }

    [Fact]
    public async Task MissingTabReturnsADenialWithoutLosingTheProvider()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        var (_, _, permission) = await fixture.PlanAsync(new { action = "read", tabId = Guid.NewGuid() });
        Assert.Empty(permission.ActionId);
        Assert.Empty(permission.ResourceReferences);
        var show = await fixture.PlanAsync(new { action = "show", tabId = Guid.NewGuid() });
        Assert.Equal("browser.use", show.Permission.ActionId);
        Assert.Empty(show.Permission.ResourceReferences);
        var recovery = await fixture.Source.ExecuteAsync(show.Context, show.Request);
        Assert.True(recovery.IsError);
        Assert.Contains("open with the original URL", recovery.Content);
        Assert.Equal("[]", (await fixture.InvokeAsync(new { action = "tabs" })).Content);
    }

    [DesktopBrowserFact]
    public Task DesktopTabStaysVisibleAddressableAndSessionOwned() => BrowserDesktop.RunAsync(async (fixture, _) =>
    {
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
        Assert.Contains("Selected Mallow", capture.Content);
        Assert.DoesNotContain("preview.invalid", capture.Content);
        Assert.DoesNotContain("selector", capture.Content);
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
    });

    [DesktopBrowserFact]
    public Task TakingControlKeepsTheDefaultViewportStableAndCaptureCanRecoverFromLargeFrames() => BrowserDesktop.RunAsync(async (fixture, desktop) =>
    {
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "index.html"),
            "<title>Board</title>Ready\n  Score 12<input type='password' value='secret'><span hidden>private</span>" + new string('x', 2_000));
        var tabId = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "index.html" }));
        var native = Assert.Single(desktop.Tabs);
        var plan = await fixture.PlanAsync(new { action = "screenshot", tabId });
        var capture = await fixture.Source.ExecuteAsync(plan.Context, plan.Request);
        Assert.False(native.ViewportChangedDuringCapture);
        Assert.False(capture.IsError, capture.Content);
        Assert.Contains("Ready Score 12", capture.Content);
        Assert.DoesNotContain("secret", capture.Content);
        Assert.DoesNotContain("private", capture.Content);
        Assert.EndsWith("…", capture.Content);
        Assert.InRange(capture.Content!.Length, 1, "Last page read: ".Length + 160);
        Assert.Single(native.CaptureEdges);
        native.MaxCaptureEdge = 640;
        var small = await fixture.InvokeAsync(new { action = "screenshot", tabId });
        Assert.Equal([1600, 1600, 640], native.CaptureEdges);
        using var image = JsonDocument.Parse(small.StructuredPayloadJson!);
        var bytes = image.RootElement.GetProperty("bytes").GetBytesFromBase64();
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), image.RootElement.GetProperty("sha256").GetString());
        native.MaxCaptureEdge = 0;
        var failed = await fixture.Source.ExecuteAsync(plan.Context, plan.Request);
        Assert.True(failed.IsError);
        Assert.Contains("read", failed.Content);
        Assert.DoesNotContain("private", failed.Content);
        Assert.Contains("Ready", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
    });

    [DesktopBrowserFact]
    public Task PageKeysAreBoundToTheApprovedDocumentAndReportTheResultingBoard() => BrowserDesktop.RunAsync(async (fixture, desktop) =>
    {
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "keys.html"), """
            <div id="board" tabindex="0">2</div><p id="events"></p>
            <script>
              document.addEventListener('keydown', event => {
                if (event.which === 37 && event.keyCode === 37 && event.key === 'ArrowLeft')
                  requestAnimationFrame(() => board.textContent = Number(board.textContent) * 2);
              });
              window.addEventListener('keyup', event => events.textContent += event.target.id + ':' + event.code + ';');
            </script>
            """);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "after.html"), """
            <p id="state">New page</p><script>document.onkeydown = () => state.textContent = 'replayed';</script>
            """);
        var tabId = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "keys.html", assets = new[] { "after.html" } }));
        var plan = await fixture.PlanAsync(new { action = "press", tabId, key = "ArrowLeft" });
        Assert.True(plan.Permission.IsMutation);
        Assert.Contains("ArrowLeft", plan.Permission.Summary);
        Assert.True((await fixture.Source.ExecuteAsync(plan.Context with { SessionId = Guid.NewGuid() }, plan.Request)).IsError);
        var single = await fixture.Source.ExecuteAsync(plan.Context, plan.Request);
        Assert.Contains(":ArrowLeft;", single.Content);
        var keys = new { action = "press", tabId, selector = "#board", keys = new[] { "ArrowDown", "ArrowLeft" } };
        var result = await fixture.InvokeAsync(keys);
        Assert.Contains("board:ArrowDown;board:ArrowLeft;", result.Content);
        using var state = JsonDocument.Parse(result.Content!);
        Assert.Equal("8", Assert.Single(state.RootElement.GetProperty("page").GetProperty("numbers").EnumerateArray()).GetProperty("value").GetString());

        var native = Assert.Single(desktop.Tabs);
        native.NavigateAfterEvaluation = new Uri(native.Address!, "after.html");
        var changed = await fixture.InvokeAsync(keys);
        Assert.Contains("navigated", changed.Summary);
        Assert.True((await fixture.Source.ExecuteAsync(plan.Context, plan.Request)).IsError);
        var afterNavigation = await fixture.InvokeAsync(new { action = "screenshot", tabId });
        Assert.DoesNotContain("ArrowLeft", afterNavigation.Content);
        Assert.Contains("New page", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
    });

    [DesktopBrowserFact]
    public Task ClosedSiteRequiresFreshSameSessionApprovalAndChatLinksStaySeparate() => BrowserDesktop.RunAsync(async (fixture, desktop) =>
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/page?q=private#part";
        async Task ReplyAsync(CancellationToken token)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            Assert.StartsWith("GET /page?q=private ", await reader.ReadLineAsync(token));
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nConnection: close\r\n\r\n<title>Reopened</title><link rel='icon' href='data:,'>Ready"u8.ToArray(), token);
        }
        // Keep fixture startup separate from the reopen and ownership budget.
        using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var reply = ReplyAsync(startup.Token);
        var tabId = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "open", url }));
        await reply;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var show = new { action = "show", tabId };
        var original = await fixture.PlanAsync(show);
        var site = desktop.View.FindControl<TextBlock>("ControlledAddress")!;
        var native = Assert.Single(desktop.Tabs);
        await native.AutomateAsync((_, _) =>
        {
            Assert.True(site.IsEffectivelyVisible);
            Assert.Equal(new Uri(url).GetLeftPart(UriPartial.Path), site.Text);
            return Task.FromResult(true);
        }, token);
        Assert.False(site.IsEffectivelyVisible);
        await fixture.InvokeAsync(new { action = "close", tabId });
        Assert.True((await fixture.Source.ExecuteAsync(original.Context, original.Request, token)).IsError);
        var reopen = await fixture.PlanAsync(show);
        Assert.DoesNotContain("private", reopen.Permission.Summary);
        Assert.NotEqual(original.Permission.ResourceReference, reopen.Permission.ResourceReference);
        Assert.True((await fixture.Source.ExecuteAsync(reopen.Context with { SessionId = Guid.NewGuid() }, reopen.Request, token)).IsError);
        reply = ReplyAsync(token);
        var fresh = BrowserFixture.TabId(await fixture.Source.ExecuteAsync(reopen.Context, reopen.Request, token));
        await reply;
        Assert.NotEqual(tabId, fresh);
        Assert.True((await fixture.Source.ExecuteAsync(reopen.Context, reopen.Request, token)).IsError);
        await fixture.Cleaner.DeleteSessionAsync(fixture.SessionId, token);
        Assert.True((await fixture.Source.ExecuteAsync(reopen.Context, reopen.Request, token)).IsError);

        var rpc = fixture.ViewRpc;
        var panel = Assert.Single((await rpc.DiscoverAsync("younics.ai.agent.tools.browser.surface")).Providers);
        reply = ReplyAsync(token);
        var opened = await rpc.InvokeAsync(panel.Endpoint, "browser-surface", "open-link",
            JsonSerializer.SerializeToElement(url), cancellationToken: token);
        await reply;
        Assert.Equal("[]", (await fixture.InvokeAsync(new { action = "tabs" })).Content);
        var tabs = await rpc.InvokeAsync(panel.Endpoint, "browser-surface", "list-tabs",
            JsonSerializer.SerializeToElement(new { }), cancellationToken: token);
        var tab = Assert.Single(tabs.EnumerateArray());
        Assert.Equal("Reopened", tab.GetProperty("title").GetString());
        Assert.Equal(opened.GetProperty("tabId").GetGuid(), tab.GetProperty("target").GetProperty("tabId").GetGuid());
        await using var observer = rpc.SubscribeAsync(panel.Endpoint, "browser-surface", "observe-tabs",
            JsonSerializer.SerializeToElement(new { }), cancellationToken: token).GetAsyncEnumerator();
        Assert.True(await observer.MoveNextAsync());
        var activity = Assert.Single(observer.Current.GetProperty("tabs").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, activity.GetProperty("stoppableAction").ValueKind);
        Assert.Equal(new Uri(url).GetLeftPart(UriPartial.Path), activity.GetProperty("tab").GetProperty("address").GetString());
        Assert.DoesNotContain("private", observer.Current.GetRawText());
        Assert.DoesNotContain("#part", observer.Current.GetRawText());
    });

    [DesktopBrowserFact]
    public Task CancellingNavigationClosesOnlyItsOwnTab() => BrowserDesktop.RunAsync(async (fixture, desktop) =>
    {
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "index.html"), "<title>Keep this tab</title>");
        var keep = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "index.html" }));
        var other = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "index.html" }));
        await fixture.InvokeAsync(new { action = "show", tabId = keep });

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
        // No other request can obtain the initial blank document.
        var rpc = fixture.ViewRpc;
        var panel = Assert.Single((await rpc.DiscoverAsync("younics.ai.agent.tools.browser.surface")).Providers);
        var visible = await rpc.InvokeAsync(panel.Endpoint, "browser-surface", "list-tabs",
            JsonSerializer.SerializeToElement(new { }), cancellationToken: deadline.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { keep, other }, visible.EnumerateArray().Select(tab => tab.GetProperty("target").GetProperty("tabId").GetGuid()));

        using var list = JsonDocument.Parse((await fixture.InvokeAsync(new { action = "tabs" })).Content!);
        Assert.Equal(new[] { keep, other }, list.RootElement.EnumerateArray().Select(tab => tab.GetProperty("tabId").GetGuid()));
        var slot = desktop.View.FindControl<Border>("NativePage")!;
        while (slot.Child != desktop.Tabs[0].View) await Task.Delay(20, deadline.Token);
        Assert.Contains("Keep this tab", (await fixture.InvokeAsync(new { action = "read", tabId = keep })).Content);
    });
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
    internal const string BrowserPackage = "younics.ai.agent.tools.browser";
    private const string LocalPackage = "younics.ai.agent.execution.local";
    internal const string DockerPackage = "younics.ai.agent.execution.docker";
    internal const string DockerBindingId = "docker-binding";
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
        AddExecutionTarget(LocalPackage, _local);
        var browserVersion = CurrentContractInventory.PackageVersionFor(BrowserPackage);
        var graph = GeneratedPackageCompositionFixture.CreateGeneratedWorker(typeof(BrowserToolSource).Assembly,
            new TestPackageContext(BrowserPackage, Root, version: browserVersion), _catalog.RpcForCaller(BrowserPackage));
        _worker = graph.Lifetime;
        foreach (var registration in graph.Options.Providers)
        {
            if (registration.ProviderId == "browser.surface")
                _catalog.AddPackagedProvider(BrowserPackage, browserVersion, SunderRpcContractDescriptor.Parse(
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

    internal void AddExecutionTarget(string packageId, object target)
        => _catalog.AddProvider(RegressionTestBindings.ExecutionTargets, target, packageId);

    internal async Task<(AgentToolExecutionContext Context, AgentToolRequest Request, AgentPermissionRequest Permission)> PlanAsync(
        object args, string targetKind = "local", string? root = null)
    {
        var workspaceId = $"preview-workspace-{targetKind}";
        var packageId = targetKind == "docker" ? DockerPackage : LocalPackage;
        var target = Assert.Single((await _catalog.ExecutionTargets.ListAsync()).Providers, value => value.PackageId == packageId);
        var workspace = new AgentWorkspaceRecord(workspaceId, "Preview", null, default, default,
            [new("path", workspaceId, root ?? Root, true, 0, default, default)]);
        var binding = new AgentWorkspaceBindingRecord(targetKind == "docker" ? DockerBindingId : "local-binding",
            workspaceId, RegressionTestBindings.ExecutionTargets, targetKind, "primary-execution-target", true, 0, default, default);
        var targetContext = new AgentExecutionTargetContext(_session, "browser-user", workspace, binding);
        if (targetKind == "docker")
        {
            // Workspace warmup verifies the container and captures the image identity before permission planning.
            var readiness = await target.Service.ReadinessAsync(targetContext);
            Assert.True(readiness.Status == AgentExecutionTargetReadinessStatus.Ready, readiness.Message);
        }
        var call = Guid.NewGuid().ToString("N");
        var context = new AgentToolExecutionContext(_session, "browser-user", workspace, binding, RunId: _run, RunRevision: 1, ToolCallId: call)
        {
            ResourceOperation = new(_run, 1, call, "", -1, "workspace-generation", "binding-generation", BrowserPackage, packageId, "activation"),
            ExecutionTarget = target.Reference,
            ExecutionTargetConfigurationGeneration = await target.Service.ConfigurationGenerationAsync(targetContext),
        };
        var request = new AgentToolRequest("browser", JsonSerializer.Serialize(args));
        Assert.Null(await Source.ValidateArgumentsAsync(request));
        var permission = Assert.IsType<AgentPermissionRequest>(await Source.PermissionAsync(context, request));
        return (context with { ApprovedResourceClaims = permission.ResourceClaims, ApprovedResourceReferences = permission.ResourceReferences }, request, permission);
    }

    internal async Task<AgentToolResult> InvokeAsync(object args, string targetKind = "local", string? root = null)
    {
        var (context, request, permission) = await PlanAsync(args, targetKind, root);
        Assert.True(permission.ActionId == "browser.use", permission.Summary);
        try
        {
            var result = await Source.ExecuteAsync(context, request);
            Assert.False(result.IsError, $"{result.ErrorCode}: {result.Content}");
            return result;
        }
        catch (SunderRpcException exception) when (_catalog.LastInvocationFailure is { } failure
                                                  && !ReferenceEquals(failure, exception))
        {
            throw new AggregateException("Browser execution failed across the Worker RPC boundary.", failure, exception);
        }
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
