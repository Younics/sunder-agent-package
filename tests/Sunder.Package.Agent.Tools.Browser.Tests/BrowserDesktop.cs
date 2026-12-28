extern alias BrowserApp;

using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Microsoft.Extensions.DependencyInjection;
using PuppeteerSharp;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using BrowserView = BrowserApp::Sunder.Package.Agent.Tools.Browser.BrowserView;

namespace Sunder.Package.Agent.Tests;

// Portable App/Worker contract fixture. Chromium evaluates the real package
// scripts in isolated contexts. Native rendering and OS input belong to Core's
// platform process probes and the installed desktop acceptance lane.
internal sealed class BrowserDesktop(IBrowser engine) : IPackageNativeBrowser
{
    internal CapturingHistoryShellViewService Shell { get; } = new();
    internal List<TestTab> Tabs { get; } = [];
    internal Window Window { get; private set; } = null!;
    internal BrowserView View { get; private set; } = null!;
    internal ServiceProvider App { get; private set; } = null!;

    internal static async Task RunAsync(Func<BrowserFixture, BrowserDesktop, Task> test)
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(BrowserTestApplication));
        await ui.Dispatch(async () =>
        {
            await using var fixture = await BrowserFixture.CreateAsync();
            await using var engine = await LaunchAsync();
            var desktop = new BrowserDesktop(engine);
            var context = new TestPackageContext(BrowserFixture.BrowserPackage, fixture.Root,
                version: CurrentContractInventory.PackageVersionFor(BrowserFixture.BrowserPackage));
            var services = new ServiceCollection();
            services.AddSingleton<IPackageContext>(context);
            services.AddSingleton<IPackageNativeBrowser>(desktop);
            services.AddSingleton<IPackageShellViewService>(desktop.Shell);
            services.AddSingleton(fixture.ViewRpc);
            ISunderAppPackageModule module = new BrowserApp::Sunder.Generated.Package.AppModule();
            module.ConfigureAppServices(services, context);
            await using var app = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
            desktop.App = app;
            using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            module.StartAppServices(app, lifetime.Token);
            desktop.View = app.GetRequiredService<BrowserView>();
            desktop.Window = new Window { Width = 710, Height = 510, Content = desktop.View };
            desktop.Window.Show();
            try
            {
                using var start = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while ((await fixture.Source.GetReadinessAsync("browser", new(fixture.SessionId, null), start.Token))?.Status
                    != AgentToolReadinessStatus.Ready)
                {
                    if (((RegressionTestRpcClient)fixture.ViewRpc).State.LastInvocationFailure is { } error) throw error;
                    await Task.Delay(20, start.Token);
                }
                await test(fixture, desktop);
            }
            finally { desktop.Window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    public async Task<IPackageNativeBrowserTab> CreateTabAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var context = await engine.CreateBrowserContextAsync(new() { DownloadBehavior = new() { Policy = DownloadPolicy.Deny } });
        var tab = new TestTab(context, await context.NewPageAsync());
        Tabs.Add(tab);
        return tab;
    }

    private static async Task<IBrowser> LaunchAsync()
    {
        IEnumerable<string> candidates = OperatingSystem.IsWindows()
            ? new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData }
                .Select(Environment.GetFolderPath).Where(Path.IsPathFullyQualified)
                .Select(root => Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"))
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "/Applications/Chromium.app/Contents/MacOS/Chromium"]
                : ["/opt/google/chrome/chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser"];
        var executable = candidates.First(File.Exists);
        for (var attempt = 1; ; attempt++)
        {
            var launcher = new Launcher();
            try
            {
                return await launcher.LaunchAsync(new LaunchOptions
                {
                    ExecutablePath = executable, Headless = true, Pipe = true,
                    Timeout = 20_000, ProtocolTimeout = 20_000, WaitForInitialPage = false,
                    IgnoredDefaultArgs = ["--disable-popup-blocking", "--no-sandbox"],
                    DownloadBehavior = new() { Policy = DownloadPolicy.Deny },
                });
            }
            catch (ProcessException error)
            {
                launcher.Process?.Dispose();
                if (attempt == 2 || error.GetBaseException() is not (ProcessException or TimeoutException or TargetClosedException or IOException))
                    throw;
                await Task.Delay(250);
            }
        }
    }

    internal sealed class TestTab(IBrowserContext context, IPage page) : IPackageNativeBrowserTab, IPackageNativeBrowserAutomation
    {
        private CancellationTokenSource? _control;
        private TaskCompletionSource? _released;
        internal TaskCompletionSource? HoldEvaluation;
        internal TaskCompletionSource? HoldInputRestore;
        internal TaskCompletionSource? HoldClose;
        internal TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RestoringInput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Uri? NavigateAfterEvaluation;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IPage Page => page;
        public Control View { get; } = new Border();
        public Uri? Address { get; private set; }
        public long DocumentRevision { get; private set; }
        public bool IsNavigating { get; private set; }
        public bool IsAutomating => _control is not null;
        internal bool CancellationRequested => _control?.IsCancellationRequested == true;
        public event EventHandler? StateChanged;
        public event Action<Uri>? NewTabRequested { add { } remove { } }

        public async Task<Uri> SetLocalContentAsync(string entryPoint, IReadOnlyDictionary<string, string> files,
            CancellationToken cancellationToken = default)
        {
            var origin = new Uri($"https://{Guid.NewGuid():N}.preview.invalid/");
            var snapshot = files.ToDictionary(item => new Uri(origin, item.Key).AbsoluteUri, item => item.Value);
            await page.SetBypassServiceWorkerAsync(true);
            await page.SetOfflineModeAsync(true);
            page.AddRequestInterceptor(request => request.Method == HttpMethod.Get && snapshot.TryGetValue(request.Url, out var file)
                ? request.RespondAsync(new()
                {
                    Status = HttpStatusCode.OK, Body = file,
                    ContentType = Path.GetExtension(request.Url) switch
                    {
                        ".js" or ".mjs" => "text/javascript", ".css" => "text/css", ".json" => "application/json", _ => "text/html",
                    },
                }) : request.AbortAsync());
            await page.SetRequestInterceptionAsync(true);
            return new Uri(origin, entryPoint);
        }

        public async Task<T> AutomateAsync<T>(Func<IPackageNativeBrowserAutomation, CancellationToken, Task<T>> run,
            CancellationToken cancellationToken = default)
        {
            if (IsAutomating) throw new InvalidOperationException();
            using var control = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _control = control;
            _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            StateChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                var result = await run(this, control.Token);
                control.Token.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                // Native input restoration can finish asynchronously after
                // the callback has produced its result.
                if (HoldInputRestore is { } restore)
                {
                    HoldInputRestore = null;
                    RestoringInput.TrySetResult();
                    await restore.Task;
                }
                _control = null;
                _released.TrySetResult();
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public async Task TakeBackControlAsync()
        {
            _control?.Cancel();
            if (_released is not null) await _released.Task;
        }

        public async Task NavigateAsync(Uri address, CancellationToken cancellationToken = default)
        {
            if (IsAutomating) throw new InvalidOperationException();
            await LoadAsync(address, cancellationToken);
        }
        Task IPackageNativeBrowserAutomation.NavigateAsync(Uri address) => LoadAsync(address, _control!.Token);

        private async Task LoadAsync(Uri address, CancellationToken token)
        {
            IsNavigating = true;
            DocumentRevision++;
            StateChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                var loading = page.GoToAsync(address.AbsoluteUri, WaitUntilNavigation.DOMContentLoaded);
                try { await loading.WaitAsync(token); }
                catch (OperationCanceledException)
                {
                    await page.CloseAsync();
                    try { await loading; } catch (PuppeteerException) { }
                    throw;
                }
                Address = new(page.Url);
            }
            finally
            {
                IsNavigating = false;
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public async Task<bool> NavigateHistoryAsync(PackageBrowserHistoryAction action, CancellationToken cancellationToken = default)
        {
            if (action != PackageBrowserHistoryAction.Reload || Address is null) return false;
            await LoadAsync(Address, cancellationToken);
            return true;
        }

        public Task<bool> NavigateHistoryAsync(long expectedDocumentRevision, PackageBrowserHistoryAction action)
            => NavigateHistoryAsync(action, _control!.Token);

        public async Task<string?> EvaluateAsync(long expectedDocumentRevision, string expression)
        {
            if (expectedDocumentRevision != DocumentRevision) throw new InvalidOperationException();
            if (HoldEvaluation is { } hold)
            {
                Entered.TrySetResult();
                await hold.Task;
            }
            _control!.Token.ThrowIfCancellationRequested();
            var result = await page.EvaluateExpressionAsync<string>($"JSON.stringify(({expression}))");
            if (NavigateAfterEvaluation is { } destination)
            {
                // Model navigation committed between the native script callback
                // and the host's second document-revision check.
                NavigateAfterEvaluation = null;
                await LoadAsync(destination, _control.Token);
                throw new InvalidOperationException("The native document changed.");
            }
            return result;
        }

        internal List<int> CaptureEdges { get; } = [];
        internal int MaxCaptureEdge { get; set; } = 2048;
        internal bool ViewportChangedDuringCapture { get; private set; }

        public async Task<byte[]> CaptureAsync(long expectedDocumentRevision, int maximumEdge = 1600)
        {
            if (!IsAutomating || DocumentRevision != expectedDocumentRevision) throw new InvalidOperationException();
            CaptureEdges.Add(maximumEdge);
            // Record any reflow introduced by the package's control indicator.
            var bounds = View.Bounds;
            View.UpdateLayout();
            ViewportChangedDuringCapture |= bounds != View.Bounds;
            if (maximumEdge > MaxCaptureEdge) throw new InvalidDataException("private native image error");
            return await page.ScreenshotDataAsync(new() { Type = ScreenshotType.Png, FullPage = false });
        }

        public async ValueTask DisposeAsync()
        {
            await TakeBackControlAsync();
            Closing.TrySetResult();
            if (HoldClose is { } close) await close.Task;
            await context.CloseAsync();
        }
    }
}
