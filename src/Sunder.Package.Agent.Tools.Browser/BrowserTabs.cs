using System.Text.Json;
using PuppeteerSharp;

namespace Sunder.Package.Agent.Tools.Browser;

public sealed partial class BrowserTabs : IAsyncDisposable
{
    private readonly SemaphoreSlim _registry = new(1);
    private readonly Dictionary<Guid, BrowserTab> _tabs = [];
    private IBrowser? _browser;
    private bool _disposed;

    internal static string? InstalledBrowser()
    {
        IEnumerable<string> candidates = OperatingSystem.IsWindows()
            ? new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData }
                .Select(Environment.GetFolderPath).Where(Path.IsPathFullyQualified)
                .Select(root => Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"))
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "/Applications/Chromium.app/Contents/MacOS/Chromium"]
                : ["/opt/google/chrome/chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser"];
        return candidates.FirstOrDefault(File.Exists);
    }

    internal async Task<string?> TryGetDocumentReferenceAsync(Guid session, Guid id, CancellationToken token)
    {
        await _registry.WaitAsync(token);
        try { return FindOpenTab(session, id)?.DocumentReference; }
        finally { _registry.Release(); }
    }

    private BrowserTab Find(Guid session, Guid id)
        => FindOpenTab(session, id) ?? throw new BrowserTabUnavailableException("That browser tab is not open in this session.");

    private BrowserTab? FindOpenTab(Guid session, Guid id)
        => _tabs.TryGetValue(id, out var tab) && tab.SessionId == session && tab.IsOpen ? tab : null;

    internal async Task<BrowserOutput> ExecuteAsync(Guid session, BrowserCommand command, BrowserPreview? preview,
        IReadOnlyList<string> approvedReferences, CancellationToken token)
    {
        if (session == Guid.Empty) throw new ArgumentException("A current session is required.");
        BrowserTab tab;
        var creating = command.Action is "open" or "preview";
        await _registry.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (command.Action == "tabs")
                return new("Browser tabs in this session", JsonSerializer.Serialize(_tabs.Values
                    .Where(item => item.SessionId == session && item.IsOpen).Select(item => item.Describe())));
            if (creating)
                tab = await CreateTabAsync(session, preview, token);
            else tab = Find(session, command.TabId!.Value);
        }
        finally { _registry.Release(); }

        // Independent tabs can run concurrently; an interaction never follows
        // the user's focus to a different tab.
        await tab.Actions.WaitAsync(creating ? CancellationToken.None : token);
        try
        {
            token.ThrowIfCancellationRequested();
            var document = tab.DocumentReference;
            if (!creating && !approvedReferences.Contains(document, StringComparer.Ordinal))
                throw new InvalidOperationException("The tab navigated since permission was checked. Request this action again.");
            if (command.Action == "close")
            {
                await CloseTabAsync(tab);
                return new("Closed the browser tab", tab.Id.ToString("D"));
            }
            var operation = VisitAsync(document);
            try { return await operation.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Input actions can auto-wait. Retire this exact page
                // before releasing the call so a late click cannot fire on it.
                await CloseTabAsync(tab);
                try { await operation; } catch (Exception e) when (e is PuppeteerException or TimeoutException or InvalidOperationException) { }
                throw;
            }
        }
        catch when (creating)
        {
            await CloseTabAsync(tab);
            throw;
        }
        finally { tab.Actions.Release(); }

        async Task<BrowserOutput> VisitAsync(string document)
        {
            var result = await tab.ApplyAsync(command, document, token);
            // Registration reserves capacity and lets session cleanup find the
            // page. Publish it only after the first authorized snapshot succeeds.
            token.ThrowIfCancellationRequested();
            if (creating) tab.MarkReady();
            if (creating || command.Action == "show") RequestPanel(tab);
            return result;
        }
    }

    private async Task<BrowserTab> CreateTabAsync(Guid session, BrowserPreview? preview, CancellationToken token)
    {
        if (_tabs.Count >= 32 || _tabs.Values.Count(item => item.SessionId == session) >= 8)
            throw new InvalidOperationException("Close an existing browser tab before opening another.");
        if (_browser is not { IsConnected: true })
        {
            var disconnected = _browser;
            _browser = null;
            if (disconnected is not null) await disconnected.DisposeAsync();
            _browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                ExecutablePath = InstalledBrowser() ?? throw new InvalidOperationException("Desktop Chrome or Chromium was not found."),
                Headless = true, Pipe = true, Timeout = 20_000, ProtocolTimeout = 20_000,
                IgnoredDefaultArgs = ["--disable-popup-blocking", "--no-sandbox"],
                DefaultViewport = new() { Width = 1000, Height = 740 },
                DownloadBehavior = new() { Policy = DownloadPolicy.Deny },
            });
        }
        token.ThrowIfCancellationRequested();
        // Each context is fresh and non-persistent, including its permissions,
        // cookies, and storage. No Sunder bridge is installed in any page.
        var context = await _browser.CreateBrowserContextAsync(new()
        {
            DownloadBehavior = new() { Policy = DownloadPolicy.Deny },
        });
        try
        {
            var page = await context.NewPageAsync();
            page.DefaultTimeout = 10_000;
            page.DefaultNavigationTimeout = 15_000;
            if (preview is not null)
            {
                await page.SetBypassServiceWorkerAsync(true);
                await page.SetOfflineModeAsync(true);
                page.AddRequestInterceptor(preview.RespondAsync);
                await page.SetRequestInterceptionAsync(true);
            }
            token.ThrowIfCancellationRequested();
            var tab = new BrowserTab(session, context, page, preview);
            tab.Observe();
            page.Popup += (_, args) => _ = ClosePopupAsync(args.PopupPage);
            page.Close += (_, _) => _ = CloseTabAsync(tab);
            _tabs.Add(tab.Id, tab);
            return tab;
        }
        catch
        {
            await context.CloseAsync();
            throw;
        }
    }

    private static async Task ClosePopupAsync(IPage popup)
    {
        try { await popup.CloseAsync(); } catch (PuppeteerException) when (popup.IsClosed || !popup.Browser.IsConnected) { }
    }

    private async Task CloseTabAsync(BrowserTab tab)
    {
        await _registry.WaitAsync();
        try
        {
            if (!_tabs.Remove(tab.Id)) return;
            ForgetPanel(tab);
        }
        finally { _registry.Release(); }
        await CloseContextAsync(tab);
    }

    private static async Task CloseContextAsync(BrowserTab tab)
    {
        try { await tab.Context.CloseAsync(); } catch (PuppeteerException) when (tab.Context.IsClosed || !tab.Context.Browser.IsConnected) { }
    }

    internal async Task DeleteSessionAsync(Guid session, CancellationToken token)
    {
        await _registry.WaitAsync(token);
        try
        {
            var owned = _tabs.Values.Where(tab => tab.SessionId == session).ToArray();
            foreach (var tab in owned)
            {
                _tabs.Remove(tab.Id);
                ForgetPanel(tab);
            }
            await Task.WhenAll(owned.Select(CloseContextAsync));
        }
        finally { _registry.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _registry.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var tab in _tabs.Values) ForgetPanel(tab);
            _tabs.Clear();
            lock (_panelGate) _panelRequested.TrySetCanceled();
            if (_browser is not null) await _browser.DisposeAsync();
        }
        finally { _registry.Release(); }
    }
}
