extern alias BrowserApp;

using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Presentation.Tests;
using Sunder.Package.Agent.TestSupport.Avalonia;
using Sunder.Sdk.Abstractions;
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
    public async Task OnlyTheBrowserPackageCanReadThePanelCatalog()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        var other = ((RegressionTestRpcClient)fixture.ViewRpc).ForCaller("test.other.package");
        var provider = Assert.Single((await other.DiscoverAsync("younics.ai.agent.tools.browser.surface")).Providers);
        var empty = JsonSerializer.SerializeToElement(new { });
        await Assert.ThrowsAsync<SunderRpcException>(() => other.InvokeAsync(provider.Endpoint, "browser-surface", "list-tabs", empty).AsTask());
        await Assert.ThrowsAsync<SunderRpcException>(() => other.InvokeAsync(provider.Endpoint, "browser-surface", "open-link",
            JsonSerializer.SerializeToElement("https://example.invalid/")).AsTask());
        var owned = await fixture.ViewRpc.InvokeAsync(provider.Endpoint, "browser-surface", "list-tabs", empty);
        Assert.Empty(owned.EnumerateArray());
    }

    [DesktopBrowserFact]
    public async Task PanelRejectsInputFromThePreviousViewportOrDocument()
    {
        await using var fixture = await BrowserFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "counter.html"), """
            <button style="position:absolute;inset:0;width:100%;height:100%"
                    onclick="this.textContent='clicked'">Waiting</button>
            """);
        var tabId = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "counter.html" }));
        var rpc = fixture.ViewRpc;
        var provider = Assert.Single((await rpc.DiscoverAsync("younics.ai.agent.tools.browser.surface")).Providers);
        async Task<JsonElement> CurrentTargetAsync()
        {
            var tabs = await rpc.InvokeAsync(provider.Endpoint, "browser-surface", "list-tabs", JsonSerializer.SerializeToElement(new { }));
            return Assert.Single(tabs.EnumerateArray()).GetProperty("target");
        }
        Task<JsonElement> ClickAsync(JsonElement target) => rpc.InvokeAsync(provider.Endpoint, "browser-surface", "send-input",
            JsonSerializer.SerializeToElement(new { target, action = "click", x = 50, y = 50, deltaX = 0, deltaY = 0, value = (string?)null })).AsTask();

        async Task<JsonElement> ReadFrameAsync(JsonElement target, string? previousHash = null, CancellationToken token = default)
        {
            await using var scope = await rpc.CreateCallScopeAsync();
            return await scope.InvokeAsync(provider.Endpoint, "browser-surface", "read-frame",
                JsonSerializer.SerializeToElement(new { target, previousHash }), cancellationToken: token);
        }

        async Task AssertStaleTargetAsync(JsonElement target)
        {
            var frame = await Assert.ThrowsAsync<SunderRpcException>(() => ReadFrameAsync(target));
            Assert.Equal((SunderRpcErrorKind.Domain, "browser.surface.unavailable"), (frame.Error.Kind, frame.Error.Code));
            var click = await Assert.ThrowsAsync<SunderRpcException>(() => ClickAsync(target));
            Assert.Equal((SunderRpcErrorKind.Domain, "browser.surface.unavailable"), (click.Error.Kind, click.Error.Code));
        }

        var beforeResize = await CurrentTargetAsync();
        await fixture.InvokeAsync(new { action = "viewport", tabId, width = 390, height = 700 });
        await AssertStaleTargetAsync(beforeResize);
        var beforeReload = await CurrentTargetAsync();
        await fixture.InvokeAsync(new { action = "reload", tabId });
        await AssertStaleTargetAsync(beforeReload);
        Assert.Contains("Waiting", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
        var current = await CurrentTargetAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadFrameAsync(current, token: new CancellationToken(true)));
        var frames = await Task.WhenAll(ReadFrameAsync(current), ReadFrameAsync(current));
        var hash = frames[0].GetProperty("sha256").GetString();
        Assert.Equal(hash, frames[1].GetProperty("sha256").GetString());
        Assert.Equal(JsonValueKind.Null, (await ReadFrameAsync(current, hash)).ValueKind);
        await ClickAsync(current);
        Assert.Contains("clicked", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
        await fixture.InvokeAsync(new { action = "close", tabId });
        await AssertStaleTargetAsync(current);

        // High-entropy pixels exercise the panel's JPEG budget independently of
        // the tool's PNG screenshot. The target must still use full coordinates.
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "large.html"), """
            <canvas width="2048" height="2048"></canvas><script>
            const ctx = document.querySelector("canvas").getContext("2d");
            const image = ctx.createImageData(2048, 2048);
            for (let i = 0; i < image.data.length; i += 65536)
                crypto.getRandomValues(image.data.subarray(i, i + 65536));
            for (let i = 3; i < image.data.length; i += 4) image.data[i] = 255;
            ctx.putImageData(image, 0, 0);
            </script>
            """);
        var large = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "large.html" }));
        await fixture.InvokeAsync(new { action = "viewport", tabId = large, width = 2048, height = 2048 });
        var full = await CurrentTargetAsync();
        var compressed = await ReadFrameAsync(full);
        Assert.Equal("image/jpeg", compressed.GetProperty("mediaType").GetString());
        Assert.InRange(compressed.GetProperty("length").GetInt64(), 1, 2 * 1024 * 1024);
        Assert.Equal(2048, (await CurrentTargetAsync()).GetProperty("width").GetInt32());
    }

    [DesktopBrowserFact]
    public async Task PackagePanelDisplaysAndInteractsWithTheExactAgentTab()
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(BrowserTestApplication));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // Keep the dispatcher pumping while a timed-out wait unwinds and closes the browser.
        await ui.Dispatch(async () =>
        {
            await using var fixture = await BrowserFixture.CreateAsync();
            var context = new TestPackageContext(BrowserView.ViewId, fixture.Root,
                version: CurrentContractInventory.PackageVersionFor(BrowserView.ViewId));
            var shell = new CapturingHistoryShellViewService();
            var services = new ServiceCollection();
            services.AddSingleton<IPackageContext>(context);
            services.AddSingleton<IPackageShellViewService>(shell);
            services.AddSingleton(fixture.ViewRpc);
            ISunderAppPackageModule module = new BrowserApp::Sunder.Generated.Package.AppModule();
            module.ConfigureAppServices(services, context);
            await using var app = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
            module.StartAppServices(app, deadline.Token);
            var view = app.GetRequiredService<BrowserView>();
            var window = new Window { Width = 710, Height = 510, Content = view };
            window.Show();
            try
            {
                var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "spike", "rapids")).FullName;
                await File.WriteAllTextAsync(Path.Combine(directory, "index.html"), """
                    <!doctype html><title>Shared tab</title><link rel="stylesheet" href="rapids.css">
                    <input id="name" style="position:absolute;left:0;top:0;width:150px;height:40px" oninput="result.textContent=this.value">
                    <button id="choose" style="position:absolute;left:0;top:60px;width:150px;height:40px">Choose</button>
                    <p id="result" style="position:absolute;top:120px">Waiting</p>
                    <script src="sim.js"></script><script src="play.js"></script>
                    """, deadline.Token);
                await File.WriteAllTextAsync(Path.Combine(directory, "rapids.css"), "body.selected { background: green }", deadline.Token);
                await File.WriteAllTextAsync(Path.Combine(directory, "sim.js"), "function select() { result.textContent += ' selected'; }", deadline.Token);
                await File.WriteAllTextAsync(Path.Combine(directory, "play.js"),
                    "choose.onclick = () => { select(); document.body.className = 'selected'; };", deadline.Token);
                await File.WriteAllTextAsync(Path.Combine(fixture.Root, "two.html"), "<title>Other</title>Sibling tab", deadline.Token);
                var first = BrowserFixture.TabId(await fixture.InvokeAsync(new
                {
                    action = "preview", path = "spike/rapids/index.html", assets = new[] { "rapids.css", "sim.js", "play.js" },
                }));
                var image = view.FindControl<Image>("ViewportImage")!;
                var host = view.FindControl<Grid>("ViewportHost")!;
                bool FitsPanel() => image.Source is Bitmap bitmap && bitmap.PixelSize.Width == Math.Round(host.Bounds.Width)
                    && bitmap.PixelSize.Height == Math.Round(host.Bounds.Height);
                await UntilAsync(FitsPanel, deadline.Token);
                window.Height = 770;
                window.Width = 470;
                await UntilAsync(() => host.Bounds.Height > host.Bounds.Width && FitsPanel(), deadline.Token);
                window.Height = 510;
                window.Width = 710;
                await UntilAsync(() => host.Bounds.Height < host.Bounds.Width && FitsPanel(), deadline.Token);
                Assert.Null(((RegressionTestRpcClient)fixture.ViewRpc).State.LastInvocationFailure);
                var second = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "two.html" }));
                await UntilAsync(() => shell.Parameters?.GetValueOrDefault("tabId") == second.ToString("D"), deadline.Token);
                await fixture.InvokeAsync(new { action = "viewport", tabId = first, width = 390, height = 700 });
                await fixture.InvokeAsync(new { action = "show", tabId = first });
                await UntilAsync(() => shell.Parameters?.GetValueOrDefault("tabId") == first.ToString("D"), deadline.Token);
                Assert.Equal(BrowserView.ViewId, shell.OpenedViewId);
                Assert.Equal(fixture.SessionId.ToString("D"), shell.Parameters!["sessionId"]);
                await view.OnNavigatedToAsync(new(shell.OpenedViewId!, shell.Parameters), deadline.Token);
                await UntilAsync(() => image.Source is Bitmap { PixelSize: { Width: 390, Height: 700 } }, deadline.Token);

                window.UpdateLayout();
                var scale = Math.Min(host.Bounds.Width / 390, host.Bounds.Height / 700);
                Assert.InRange(scale, 0.1, 1);
                var location = host.TranslatePoint(new Point((host.Bounds.Width - 390 * scale) / 2 + 40 * scale,
                    (host.Bounds.Height - 700 * scale) / 2 + 20 * scale), window)!.Value;
                window.MouseDown(location, MouseButton.Left);
                window.MouseUp(location, MouseButton.Left);
                window.KeyTextInput("from Sunder");
                while (!(await fixture.InvokeAsync(new { action = "read", tabId = first })).Content!.Contains("from Sunder", StringComparison.Ordinal))
                    await Task.Delay(40, deadline.Token);

                var reload = view.FindControl<Button>("ReloadButton")!;
                await UntilAsync(() => reload.IsEnabled, deadline.Token);
                ((RegressionTestRpcClient)fixture.ViewRpc).State.FailNextResponseContentRegistration(new IOException("Frame transfer interrupted"));
                var result = await fixture.InvokeAsync(new { action = "click", tabId = first, selector = "#choose" });
                Assert.Contains("from Sunder selected", result.Content);
                await UntilAsync(() => !reload.IsEnabled, deadline.Token);
                Assert.IsType<Bitmap>(image.Source);
                Assert.False(view.FindControl<TextBlock>("EmptyMessage")!.IsVisible);
                // Observe actual pixels in the panel independently of the tool's DOM result.
                var center = host.TranslatePoint(new Point(host.Bounds.Width / 2, host.Bounds.Height / 2), window)!.Value;
                await UntilAsync(() => reload.IsEnabled && IsGreenAt(window, center), deadline.Token);
                UiCapture.Save(window, "browser-package-view");
                Assert.Contains("Sibling tab", (await fixture.InvokeAsync(new { action = "read", tabId = second })).Content);

                var tabStrip = view.FindControl<ListBox>("TabStrip")!;
                Assert.Equal(0, tabStrip.SelectedIndex);
                Assert.Equal(2, tabStrip.Items.Count);
                var scroller = Assert.Single(tabStrip.GetVisualDescendants().OfType<ScrollViewer>());
                var labels = tabStrip.GetVisualDescendants().OfType<TextBlock>().Select(label => label.Text);
                Assert.Contains("Shared tab", labels);
                Assert.Contains("Other", labels);

                tabStrip.MaxWidth = 330;
                window.UpdateLayout();
                await UntilAsync(() => scroller.Viewport.Width > 0 && scroller.Extent.Width > scroller.Viewport.Width,
                    deadline.Token);
                tabStrip.SelectedIndex = 1;
                await UntilAsync(FitsPanel, deadline.Token);
                await UntilAsync(() => scroller.Offset.X > 0, deadline.Token);

                var selectedHeader = tabStrip.SelectedItem;
                tabStrip.MaxWidth = double.PositiveInfinity;
                window.UpdateLayout();
                await UntilAsync(() => scroller.Extent.Width <= scroller.Viewport.Width && scroller.Offset.X == 0,
                    deadline.Token);
                var inactiveTab = Assert.IsType<ListBoxItem>(tabStrip.ContainerFromIndex(0));
                var close = Assert.Single(inactiveTab.GetVisualDescendants().OfType<Button>(), button => button.Name == "CloseTabButton");
                var closeCenter = new Point(close.Bounds.Width / 2, close.Bounds.Height / 2);
                // The arranged bounds can update before the compositor's hit-test scene.
                await UntilAsync(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return close.GetVisualsAt(closeCenter).Any(visual => visual == close || close.IsVisualAncestorOf(visual));
                }, deadline.Token);
                var closePoint = close.TranslatePoint(closeCenter, window)!.Value;
                var clicked = false;
                close.Click += (_, _) => clicked = true;
                window.MouseDown(closePoint, MouseButton.Left);
                window.MouseUp(closePoint, MouseButton.Left);
                Assert.True(clicked, "The pointer did not activate the inactive tab's close button.");
                await UntilAsync(() => tabStrip.ItemCount == 1, deadline.Token);
                Assert.Same(selectedHeader, tabStrip.SelectedItem);
                Assert.Contains("Sibling tab", (await fixture.InvokeAsync(new { action = "read", tabId = second })).Content);

                window.Content = null;
                Assert.Null(image.Source);
                window.Content = view;
                await UntilAsync(FitsPanel, deadline.Token);

                await fixture.Cleaner.DeleteSessionAsync(fixture.SessionId, deadline.Token);
                await UntilAsync(() => image.Source is null && tabStrip.ItemCount == 0, deadline.Token);

                var reopened = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "two.html" }));
                await view.OnNavigatedToAsync(new(BrowserView.ViewId, new Dictionary<string, string?>
                {
                    ["sessionId"] = fixture.SessionId.ToString("D"), ["tabId"] = reopened.ToString("D"),
                }), deadline.Token);
                await UntilAsync(() => image.Source is Bitmap, deadline.Token);
                // Package retirement disposes its service provider from a background thread.
                await Task.Run(() => app.DisposeAsync().AsTask(), deadline.Token).WaitAsync(deadline.Token);
                Assert.Null(image.Source);
                await view.DisposeAsync();
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    private static async Task UntilAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(30, token);
    }

    private static bool IsGreenAt(Window window, Point point)
    {
        using var frame = window.CaptureRenderedFrame();
        if (frame is null) return false;
        using var buffer = frame.Lock();
        var pixel = (int)(point.Y * window.RenderScaling) * buffer.RowBytes + (int)(point.X * window.RenderScaling) * 4;
        // Green is the middle color channel in both BGRA and RGBA.
        return Marshal.ReadByte(buffer.Address, pixel) < 10
            && Marshal.ReadByte(buffer.Address, pixel + 1) is >= 120 and <= 138
            && Marshal.ReadByte(buffer.Address, pixel + 2) < 10;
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
        // In the App the theme manager supplies these brushes. The headless
        // fixture needs them too so the icon buttons have a painted hit surface.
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
