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

        var beforeResize = await CurrentTargetAsync();
        await fixture.InvokeAsync(new { action = "viewport", tabId, width = 390, height = 700 });
        await Assert.ThrowsAsync<SunderRpcException>(() => ClickAsync(beforeResize));
        var beforeReload = await CurrentTargetAsync();
        await fixture.InvokeAsync(new { action = "reload", tabId });
        await Assert.ThrowsAsync<SunderRpcException>(() => ClickAsync(beforeReload));
        Assert.Contains("Waiting", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
        await ClickAsync(await CurrentTargetAsync());
        Assert.Contains("clicked", (await fixture.InvokeAsync(new { action = "read", tabId })).Content);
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
                await File.WriteAllTextAsync(Path.Combine(fixture.Root, "one.html"), """
                    <!doctype html><title>Shared tab</title><body style="background:#aac">
                    <input id="name" style="position:absolute;left:0;top:0;width:150px;height:40px" oninput="result.textContent=this.value">
                    <button id="choose" style="position:absolute;left:0;top:60px;width:150px;height:40px"
                    onclick="document.body.style.background='green';result.textContent+=' selected'">Choose</button>
                    <p id="result" style="position:absolute;top:120px">Waiting</p>
                    """, deadline.Token);
                await File.WriteAllTextAsync(Path.Combine(fixture.Root, "two.html"), "<title>Other</title>Sibling tab", deadline.Token);
                var first = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "one.html" }));
                var second = BrowserFixture.TabId(await fixture.InvokeAsync(new { action = "preview", path = "two.html" }));
                await UntilAsync(() => shell.Parameters?.GetValueOrDefault("tabId") == second.ToString("D"), deadline.Token);
                await fixture.InvokeAsync(new { action = "viewport", tabId = first, width = 390, height = 700 });
                await fixture.InvokeAsync(new { action = "show", tabId = first });
                await UntilAsync(() => shell.Parameters?.GetValueOrDefault("tabId") == first.ToString("D"), deadline.Token);
                Assert.Equal(BrowserView.ViewId, shell.OpenedViewId);
                Assert.Equal(fixture.SessionId.ToString("D"), shell.Parameters!["sessionId"]);
                await view.OnNavigatedToAsync(new(shell.OpenedViewId!, shell.Parameters), deadline.Token);
                var image = view.FindControl<Image>("ViewportImage")!;
                await UntilAsync(() => image.Source is Bitmap { PixelSize: { Width: 390, Height: 700 } }, deadline.Token);

                var host = view.FindControl<Grid>("ViewportHost")!;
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

                var result = await fixture.InvokeAsync(new { action = "click", tabId = first, selector = "#choose" });
                Assert.Contains("from Sunder selected", result.Content);
                // Observe actual pixels in the panel independently of the tool's DOM result.
                var center = host.TranslatePoint(new Point(host.Bounds.Width / 2, host.Bounds.Height / 2), window)!.Value;
                await UntilAsync(() => IsGreenAt(window, center), deadline.Token);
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
                await UntilAsync(() => image.Source is Bitmap { PixelSize: { Width: 1000, Height: 740 } }, deadline.Token);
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
                await UntilAsync(() => image.Source is Bitmap { PixelSize: { Width: 1000, Height: 740 } }, deadline.Token);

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
