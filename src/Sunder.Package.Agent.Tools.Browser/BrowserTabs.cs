using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Tools.Browser;

public sealed partial class BrowserTabs(IPackageContext packageContext) : IAsyncDisposable
{
    private readonly ILogger<BrowserTabs> _logger = packageContext.Logging.LoggerFactory.CreateLogger<BrowserTabs>();
    private readonly SemaphoreSlim _registry = new(1);
    private readonly Dictionary<Guid, BrowserTab> _tabs = [];
    // User-clicked links never inherit a tool session supplied by a navigation caller.
    private readonly Guid _userTabs = Guid.NewGuid();
    // Kept only in memory. A closed page has no surviving context or approval.
    private readonly List<ClosedPage> _closed = [];
    private sealed record ClosedPage(Guid Session, Guid Id, string Url, string Reference);
    private IBrowser? _browser;
    private bool _disposed;

    internal async Task<BrowserViewTarget> OpenLinkAsync(string url, CancellationToken token)
    {
        var command = new BrowserCommand("open", Url: url);
        command.Validate();
        var result = await ExecuteAsync(_userTabs, command, null, [], token);
        return result.Target!;
    }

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

    internal async Task<(string? Reference, string? ReopenOrigin)> ResolveTargetAsync(
        Guid session, Guid id, bool allowReopen, CancellationToken token)
    {
        await _registry.WaitAsync(token);
        try
        {
            if (FindOpenTab(session, id) is { } open) return (open.DocumentReference, null);
            if (allowReopen && _closed.Find(page => page.Session == session && page.Id == id) is { } closed)
                return (closed.Reference, new Uri(closed.Url).GetLeftPart(UriPartial.Authority));
            return default;
        }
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
        ClosedPage? reopening = null;
        var creating = command.Action is "open" or "preview";
        await _registry.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (command.Action == "tabs")
                return new("Browser tabs in this session", JsonSerializer.Serialize(_tabs.Values
                    .Where(item => item.SessionId == session && item.IsOpen).Select(item => item.Describe())));
            if (command.Action == "show" && FindOpenTab(session, command.TabId!.Value) is null)
            {
                reopening = _closed.Find(page => page.Session == session && page.Id == command.TabId);
                if (reopening is null || !approvedReferences.Contains(reopening.Reference, StringComparer.Ordinal))
                    throw new BrowserTabUnavailableException("That tab is no longer available. Use open with the original URL, or preview for a workspace file.");
                command = new("open", Url: reopening.Url);
                command.Validate();
                creating = true;
            }
            if (creating)
            {
                tab = await CreateTabAsync(session, preview, token);
                if (reopening is not null) _closed.Remove(reopening);
            }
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
                await CloseTabAsync(tab, remember: true);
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
            // A user link is already being opened by its panel. Return the
            // selection directly so a second navigation cannot supersede it.
            if (session == _userTabs) return result with { Target = tab.ViewTarget() };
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
            _browser = await LaunchBrowserAsync(token);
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

    private async Task<IBrowser> LaunchBrowserAsync(CancellationToken token)
    {
        var executable = InstalledBrowser() ?? throw new InvalidOperationException("Desktop Chrome or Chromium was not found.");
        for (var attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var launcher = new Launcher();
            var started = Stopwatch.GetTimestamp();
            try
            {
                return await launcher.LaunchAsync(new LaunchOptions
                {
                    ExecutablePath = executable,
                    Headless = true,
                    Pipe = true,
                    Timeout = 20_000,
                    ProtocolTimeout = 20_000,
                    // We create the first page ourselves in an isolated context.
                    WaitForInitialPage = false,
                    IgnoredDefaultArgs = ["--disable-popup-blocking", "--no-sandbox"],
                    DefaultViewport = new() { Width = 1000, Height = 740 },
                    DownloadBehavior = new() { Policy = DownloadPolicy.Deny },
                });
            }
            catch (ProcessException error)
            {
                // LaunchAsync already stopped the failed process and cleaned its profile.
                // Release its pipe handles before attempting a fresh launch.
                launcher.Process?.Dispose();
                token.ThrowIfCancellationRequested();
                var cause = error.GetBaseException();
                _logger.LogWarning(
                    "Chrome startup attempt {Attempt} failed after {ElapsedMilliseconds:F0} ms ({FailureType}, 0x{FailureCode:X8}).",
                    attempt, Stopwatch.GetElapsedTime(started).TotalMilliseconds, cause.GetType().Name, cause.HResult);
                // Only retry startup: no page, navigation, or user input has been sent.
                if (attempt == 2 || cause is not (ProcessException or TimeoutException or TargetClosedException or IOException))
                    throw;
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            }
        }
    }

    private static async Task ClosePopupAsync(IPage popup)
    {
        try { await popup.CloseAsync(); } catch (PuppeteerException) when (popup.IsClosed || !popup.Browser.IsConnected) { }
    }

    private async Task CloseTabAsync(BrowserTab tab, bool remember = false)
    {
        await _registry.WaitAsync();
        try
        {
            if (!_tabs.Remove(tab.Id)) return;
            if (remember && tab.SessionId != _userTabs && tab.ReopenUrl is { } url)
            {
                if (_closed.Count == 32) _closed.RemoveAt(0);
                _closed.Add(new(tab.SessionId, tab.Id, url, $"browser:reopen:{Guid.NewGuid():N}"));
            }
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
            _closed.RemoveAll(page => page.Session == session);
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
            _closed.Clear();
            lock (_panelGate) _panelRequested.TrySetCanceled();
            if (_browser is not null) await _browser.DisposeAsync();
        }
        finally { _registry.Release(); }
    }
}
