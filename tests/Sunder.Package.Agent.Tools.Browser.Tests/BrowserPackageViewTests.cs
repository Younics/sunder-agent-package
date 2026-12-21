extern alias BrowserApp;

using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Presentation.Tests;
using Sunder.Package.Agent.TestSupport.Avalonia;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Rpc;
using Xunit;
using BrowserView = BrowserApp::Sunder.Package.Agent.Tools.Browser.BrowserView;

namespace Sunder.Package.Agent.Tests;

public sealed class BrowserPackageViewTests
{
    [Fact]
    public void GeneratedAppRegistersBrowserInTheMiddleHotbar()
    {
        var registry = new RecordingPackageContributionRegistry();
        ISunderAppPackageModule module = new BrowserApp::Sunder.Generated.Package.AppModule();
        using var services = new ServiceCollection().BuildServiceProvider();
        module.RegisterAppContributions(registry, services);
        var view = Assert.Single(registry.PackageViews);
        Assert.Equal(typeof(BrowserView), view.ViewType);
        Assert.Equal(("younics.ai.agent.tools.browser", "Browser", PackageViewPlacement.Middle, true),
            (view.Registration.Id, view.Registration.Name, view.Registration.DefaultPlacement, view.Registration.ShowInHotbarByDefault));
        Assert.Equal("Assets/browser-icon.png", view.Registration.IconAssetPath);
    }

    [Fact]
    public async Task CancelledAndDisconnectedRequestsNeverReachAnotherDocument()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rpc = fixture.ViewRpc;
        var provider = Assert.Single((await rpc.DiscoverAsync("younics.ai.agent.tools.browser.surface")).Providers);
        IAsyncEnumerator<JsonElement> Connect() => rpc.SubscribeAsync(provider.Endpoint, "browser-surface", "watch",
            JsonSerializer.SerializeToElement(Guid.NewGuid()), cancellationToken: deadline.Token).GetAsyncEnumerator();
        Task<JsonElement> Open(string path, CancellationToken token) => rpc.InvokeAsync(provider.Endpoint, "browser-surface",
            "open-link", JsonSerializer.SerializeToElement("https://example.invalid/" + path), cancellationToken: token).AsTask();

        Task<JsonElement> dispatched;
        await using (var first = Connect())
        {
            Assert.True(await first.MoveNextAsync());
            Assert.Equal("connected", first.Current.GetProperty("action").GetString());
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var queued = Open("cancelled", stop.Token);
            Assert.False(queued.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(3)));
            dispatched = Open("disconnected", deadline.Token);
            Assert.True(await first.MoveNextAsync());
            Assert.Equal("https://example.invalid/disconnected", first.Current.GetProperty("url").GetString());
        }
        await Assert.ThrowsAsync<SunderRpcException>(() => dispatched);
        Task<JsonElement> fresh;
        await using (var second = Connect())
        {
            Assert.True(await second.MoveNextAsync());
            Assert.Equal("connected", second.Current.GetProperty("action").GetString());
            fresh = Open("fresh", deadline.Token);
            Assert.True(await second.MoveNextAsync());
            Assert.Equal("https://example.invalid/fresh", second.Current.GetProperty("url").GetString());
        }
        await Assert.ThrowsAsync<SunderRpcException>(() => fresh);
    }

    [Fact]
    public async Task OnlyTheBrowserPackageCanReadThePanelCatalog()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        var other = ((RegressionTestRpcClient)fixture.ViewRpc).ForCaller("test.other.package");
        var provider = Assert.Single((await other.DiscoverAsync("younics.ai.agent.tools.browser.surface")).Providers);
        var empty = JsonSerializer.SerializeToElement(new { });
        await Assert.ThrowsAsync<SunderRpcException>(() => other.InvokeAsync(provider.Endpoint, "browser-surface", "list-tabs", empty).AsTask());
        await Assert.ThrowsAsync<SunderRpcException>(() => other.InvokeAsync(provider.Endpoint, "browser-surface", "open-link",
            JsonSerializer.SerializeToElement("https://example.invalid/")).AsTask());
        await using var stream = other.SubscribeAsync(provider.Endpoint, "browser-surface", "watch",
            JsonSerializer.SerializeToElement(Guid.NewGuid())).GetAsyncEnumerator();
        await Assert.ThrowsAsync<SunderRpcException>(() => stream.MoveNextAsync().AsTask());
        var owned = await fixture.ViewRpc.InvokeAsync(provider.Endpoint, "browser-surface", "list-tabs", empty);
        Assert.Empty(owned.EnumerateArray());
    }

    [DesktopBrowserFact]
    public Task PanelDrainsAcceptedWorkBeforeHandBackAndRejectsStaleDocument() => BrowserDesktop.RunAsync(async (fixture, desktop) =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "counter.html"), """
            <button id="count" onclick="this.textContent=this.textContent==='Waiting'?'clicked':'repeated'">Waiting</button>
            """);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "next.html"), """
            <button id="count" onclick="this.textContent='replayed'">New document</button>
            """);
        var tabId = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "counter.html", assets = new[] { "next.html" } }));
        var native = Assert.Single(desktop.Tabs);
        var view = desktop.View;
        var window = desktop.Window;
        var release = view.FindControl<Button>("TakeBackButton")!;
        var reload = view.FindControl<Button>("ReloadButton")!;
        var address = view.FindControl<TextBox>("Address")!;
        var viewport = view.FindControl<Grid>("ViewportHost")!;
        window.UpdateLayout();
        var original = viewport.Bounds;
        var (context, request, _) = await fixture.PlanAsync(new { action = "click", tabId, selector = "#count" });
        var queued = await fixture.PlanAsync(new { action = "click", tabId, selector = "#count" });
        var hold = native.HoldEvaluation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var click = fixture.Source.ExecuteAsync(context, request).AsTask();
            await native.Entered.Task.WaitAsync(deadline.Token);
            var next = fixture.Source.ExecuteAsync(queued.Context, queued.Request).AsTask();
            Assert.True(release.IsEffectivelyVisible);
            Assert.False(reload.IsEnabled);
            window.UpdateLayout();
            Assert.Equal(original, viewport.Bounds);
            UiCapture.Save(window, "browser-control-wide");
            window.Width = 320;
            await UntilAsync(() => viewport.Bounds.Width <= 320 && native.View.Bounds.Size == viewport.Bounds.Size, deadline.Token);
            var end = release.TranslatePoint(new Point(release.Bounds.Width, release.Bounds.Height), window)!.Value;
            Assert.InRange(end.X, release.Bounds.Width, window.Bounds.Width);
            Assert.InRange(end.Y, release.Bounds.Height, viewport.Bounds.Top);
            Assert.False(address.IsEffectivelyVisible);
            Assert.False(view.FindControl<TextBlock>("ControlledAddress")!.IsEffectivelyVisible);
            UiCapture.Save(window, "browser-control-narrow");
            release.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(release.IsEnabled);
            Assert.True(native.IsAutomating);
            Assert.False(click.IsCompleted);
            hold.SetResult();
            Assert.True((await click.WaitAsync(deadline.Token)).IsError);
            Assert.True((await next.WaitAsync(deadline.Token)).IsError);
            Assert.False(native.IsAutomating);
            Assert.False(release.IsEffectivelyVisible);
            Assert.True(reload.IsEnabled);
            Assert.True(address.IsEffectivelyVisible);
            window.UpdateLayout();
            Assert.Equal(original.Height, viewport.Bounds.Height);
        }
        finally { hold.TrySetResult(); }
        Assert.True((await fixture.Source.ExecuteAsync(context, request)).IsError);
        Assert.Contains("Waiting", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
        var beforeReload = await fixture.PlanAsync(new { action = "click", tabId, selector = "#count" });
        await native.NavigateHistoryAsync(PackageBrowserHistoryAction.Reload);
        Assert.True((await fixture.Source.ExecuteAsync(beforeReload.Context, beforeReload.Request)).IsError);
        Assert.Contains("Waiting", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
        // Taking control during native input restoration must still invalidate
        // queued approvals. The completed click itself must keep its receipt.
        var afterReload = await fixture.PlanAsync(new { action = "click", tabId, selector = "#count" });
        var restore = native.HoldInputRestore = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var clicked = fixture.InvokeAsync(new { action = "click", tabId, selector = "#count" });
            await native.RestoringInput.Task.WaitAsync(deadline.Token);
            var next = fixture.Source.ExecuteAsync(afterReload.Context, afterReload.Request).AsTask();
            Assert.True(release.IsEffectivelyVisible);
            release.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(release.IsEnabled);
            restore.SetResult();
            Assert.Contains("clicked", (await clicked).Content);
            Assert.True((await next.WaitAsync(deadline.Token)).IsError);
            Assert.Contains("clicked", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
        }
        finally { restore.TrySetResult(); }
        native.NavigateAfterEvaluation = new Uri(native.Address!, "next.html");
        var navigating = await fixture.InvokeAsync(new { action = "click", tabId, selector = "#count" });
        Assert.Contains("navigated", navigating.Summary);
        Assert.DoesNotContain("New document", navigating.Content);
        Assert.Contains("New document", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
    });

    [DesktopBrowserFact]
    public Task PackagePanelDisplaysAndInteractsWithTheExactAgentTab() => BrowserDesktop.RunAsync(async (fixture, desktop) =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var view = desktop.View;
        var window = desktop.Window;
        var shell = desktop.Shell;
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "spike", "rapids")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "index.html"), """
            <!doctype html><title>Shared tab</title><link rel="stylesheet" href="rapids.css">
            <input id="name" oninput="result.textContent=this.value"><button id="choose">Choose</button>
            <p id="result">Waiting</p><script src="sim.js"></script><script src="play.js"></script>
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "rapids.css"), "body.selected { background: green }");
        await File.WriteAllTextAsync(Path.Combine(directory, "sim.js"), "function select() { result.textContent += ' selected'; }");
        await File.WriteAllTextAsync(Path.Combine(directory, "play.js"),
            "choose.onclick = () => { select(); document.body.className = 'selected'; };");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "two.html"), "<title>Other</title>Sibling tab");
        var first = BrowserFixture.TabId(await fixture.InvokeAsync(new
        {
            action = "preview", path = "spike/rapids/index.html", assets = new[] { "rapids.css", "sim.js", "play.js" },
        }));
        var native = Assert.Single(desktop.Tabs);
        var slot = view.FindControl<Border>("NativePage")!;
        var host = view.FindControl<Grid>("ViewportHost")!;
        bool FitsPanel() => slot.Child?.Bounds.Size == host.Bounds.Size;
        Assert.Same(native.View, slot.Child);
        window.Height = 770;
        window.Width = 470;
        await UntilAsync(() => host.Bounds.Height > host.Bounds.Width && FitsPanel(), deadline.Token);
        window.Height = 510;
        window.Width = 710;
        await UntilAsync(() => host.Bounds.Height < host.Bounds.Width && FitsPanel(), deadline.Token);
        var second = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "two.html" }));
        Assert.Same(desktop.Tabs[1].View, slot.Child);
        Assert.Equal(second.ToString("D"), shell.Parameters?["tabId"]);
        await fixture.InvokeAsync(new { action = "viewport", tabId = first, width = 390, height = 700 });
        await fixture.InvokeAsync(new { action = "show", tabId = first });
        Assert.Equal(first.ToString("D"), shell.Parameters?["tabId"]);
        Assert.Equal(BrowserView.ViewId, shell.OpenedViewId);
        Assert.Equal(fixture.SessionId.ToString("D"), shell.Parameters!["sessionId"]);
        await view.OnNavigatedToAsync(new(shell.OpenedViewId!, shell.Parameters), deadline.Token);
        Assert.Same(native.View, slot.Child);
        Assert.Equal(new Size(390, 700), native.View.Bounds.Size);
        // The user's edit is made directly in the page. The Worker sees that
        // same DOM when the Agent reads and interacts with the approved tab.
        await native.Page.TypeAsync("#name", "from Sunder");
        Assert.Contains("from Sunder", (await fixture.InvokeAsync(new { action = "read", tabId = first })).Content);
        var result = await fixture.InvokeAsync(new { action = "click", tabId = first, selector = "#choose" });
        Assert.Contains("from Sunder selected", result.Content);
        Assert.Equal("rgb(0, 128, 0)", await native.Page.EvaluateExpressionAsync<string>("getComputedStyle(document.body).backgroundColor"));
        Assert.False(view.FindControl<TextBlock>("EmptyMessage")!.IsVisible);
        UiCapture.Save(window, "browser-package-view");
        var tabStrip = view.FindControl<ListBox>("TabStrip")!;
        Assert.Equal(0, tabStrip.SelectedIndex);
        Assert.Equal(2, tabStrip.Items.Count);
        var scroller = Assert.Single(tabStrip.GetVisualDescendants().OfType<ScrollViewer>());
        var labels = tabStrip.GetVisualDescendants().OfType<TextBlock>().Select(label => label.Text);
        Assert.Contains("Shared tab", labels);
        Assert.Contains("Other", labels);
        tabStrip.MaxWidth = 330;
        window.UpdateLayout();
        await UntilAsync(() => scroller.Viewport.Width > 0 && scroller.Extent.Width > scroller.Viewport.Width, deadline.Token);
        tabStrip.SelectedIndex = 1;
        await UntilAsync(FitsPanel, deadline.Token);
        await UntilAsync(() => scroller.Offset.X > 0, deadline.Token);
        var selectedHeader = tabStrip.SelectedItem;
        tabStrip.MaxWidth = double.PositiveInfinity;
        window.UpdateLayout();
        await UntilAsync(() => scroller.Extent.Width <= scroller.Viewport.Width && scroller.Offset.X == 0, deadline.Token);
        var inactiveTab = Assert.IsType<ListBoxItem>(tabStrip.ContainerFromIndex(0));
        var close = Assert.Single(inactiveTab.GetVisualDescendants().OfType<Button>(), button => button.Name == "CloseTabButton");
        var closeCenter = new Point(close.Bounds.Width / 2, close.Bounds.Height / 2);
        await UntilAsync(() =>
        {
            using var frame = window.CaptureRenderedFrame();
            return close.GetVisualsAt(closeCenter).Any(visual => visual == close || close.IsVisualAncestorOf(visual));
        }, deadline.Token);
        var closePoint = close.TranslatePoint(closeCenter, window)!.Value;
        window.MouseDown(closePoint, MouseButton.Left);
        window.MouseUp(closePoint, MouseButton.Left);
        await UntilAsync(() => tabStrip.ItemCount == 1, deadline.Token);
        Assert.Same(selectedHeader, tabStrip.SelectedItem);
        Assert.Contains("Sibling tab", (await fixture.InvokeAsync(new { action = "read", tabId = second })).Content);
        window.Content = null;
        window.UpdateLayout();
        Assert.Null(slot.Child);
        window.Content = view;
        await UntilAsync(FitsPanel, deadline.Token);
        Assert.Same(desktop.Tabs[1].View, slot.Child);
        await fixture.Cleaner.DeleteSessionAsync(fixture.SessionId, deadline.Token);
        await UntilAsync(() => slot.Child is null && tabStrip.ItemCount == 0, deadline.Token);
        await fixture.InvokeAsync(new { action = "preview", path = "two.html" });
        await Task.Run(() => desktop.App.DisposeAsync().AsTask(), deadline.Token).WaitAsync(deadline.Token);
        Assert.Null(slot.Child);
        await view.DisposeAsync();
    });

    private static async Task UntilAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(30, token);
    }
}

public sealed class BrowserTestApplication : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<BrowserTestApplication>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
        Resources["Sunder.Brush.Surface.Base"] = Brush.Parse("#17191C");
        Resources["Sunder.Brush.Surface.Raised"] = Brush.Parse("#1D2024");
        Resources["Sunder.Brush.Surface.Hover"] = Brush.Parse("#2A2E33");
        Resources["Sunder.Brush.Border.Subtle"] = Brush.Parse("#30343C");
        Resources["Sunder.Brush.Border.Strong"] = Brush.Parse("#3A3E44");
        Resources["Sunder.Brush.Foreground.Primary"] = Brush.Parse("#F2F3F4");
        Resources["Sunder.Brush.Foreground.Secondary"] = Brush.Parse("#C5C9CE");
        Resources["Sunder.Brush.Foreground.Muted"] = Brush.Parse("#8D949C");
        Resources["Sunder.Brush.Accent"] = Brush.Parse("#D6A247");
        Resources["Sunder.FontSize.Caption"] = 12.0;
    }
}
