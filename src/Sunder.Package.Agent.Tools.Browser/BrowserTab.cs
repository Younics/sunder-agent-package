using System.Security.Cryptography;
using System.Text.Json;
using PuppeteerSharp;

namespace Sunder.Package.Agent.Tools.Browser;

internal sealed class BrowserTab(Guid sessionId, IBrowserContext context, IPage page, BrowserPreview? preview)
{
    private readonly Queue<string> _console = new();
    private readonly Queue<string> _failures = new();
    private readonly object _logGate = new();
    private volatile DocumentTitle? _title;
    internal Guid SessionId { get; } = sessionId;
    internal Guid Id { get; } = Guid.NewGuid();
    internal IBrowserContext Context { get; } = context;
    internal IPage Page { get; } = page;
    internal SemaphoreSlim Actions { get; } = new(1);
    private volatile bool _ready;
    private volatile bool _retired;
    internal bool IsOpen => _ready && !_retired && !Page.IsClosed;
    private bool _fixedViewport;
    internal string? ReopenUrl => preview is null && IsOpen && Page.Url is { Length: <= 8192 } url
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        && uri.UserInfo.Length == 0 && uri.Host.Length != 0 ? url : null;
    internal void MarkReady() => _ready = true;
    internal void Retire() => _retired = true;
    private long _document;
    internal string DocumentReference => $"browser:{Id:D}:{Interlocked.Read(ref _document)}";

    internal void Observe()
    {
        Page.Console += (_, args) => Record(_console, $"{args.Message.Type}: {args.Message.Text}");
        Page.PageError += (_, args) => Record(_console, $"pageerror: {args.Message}");
        Page.RequestFailed += (_, args) => Record(_failures, $"{args.Request.Method} {SafeUrl(args.Request.Url)}: {args.Request.FailureText}");
        Page.Response += (_, args) =>
        {
            if ((int)args.Response.Status >= 400) Record(_failures, $"HTTP {(int)args.Response.Status}: {SafeUrl(args.Response.Url)}");
        };
        Page.FrameNavigated += (_, args) =>
        {
            if (args.Frame == Page.MainFrame) Interlocked.Increment(ref _document);
        };
    }

    internal object Describe() => new { tabId = Id, url = SafeUrl(Page.Url), preview = preview is not null };

    internal BrowserViewTab ViewTab()
    {
        var target = ViewTarget();
        var title = _title is { } cached && cached.Document == target.Document ? cached.Text : null;
        return new(target, SafeUrl(Page.Url), preview is not null, title);
    }

    internal BrowserViewTarget ViewTarget() => new(SessionId, Id, DocumentReference, Page.Viewport.Width, Page.Viewport.Height);

    internal async Task FitPanelAsync(int width, int height)
    {
        if (!_fixedViewport && (Page.Viewport.Width != width || Page.Viewport.Height != height))
            await Page.SetViewportAsync(new() { Width = width, Height = height });
    }

    internal void RequireViewTarget(BrowserViewTarget target)
    {
        RequireSameDocument(target.Document);
        if (target != ViewTarget()) throw new BrowserTabUnavailableException("The browser viewport changed. Wait for the current frame.");
    }

    private void RequireWebDocument()
    {
        if (_retired || Page.IsClosed || !Uri.TryCreate(Page.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || preview is not null && !preview.ContainsDocument(uri))
            throw new BrowserTabUnavailableException("This tab no longer displays an authorized web document.");
    }

    private void RequireSameDocument(string expected)
    {
        RequireWebDocument();
        if (DocumentReference != expected)
            throw new BrowserTabUnavailableException("The tab navigated since permission was checked. Request this action again.");
    }

    internal async Task<BrowserOutput> ApplyAsync(BrowserCommand command, string approvedDocument, CancellationToken token)
    {
        if (command.Action is not ("open" or "preview" or "navigate")) RequireSameDocument(approvedDocument);
        switch (command.Action)
        {
            case "preview": await Page.GoToAsync(preview!.EntryUrl, WaitUntilNavigation.DOMContentLoaded); break;
            case "open":
            case "navigate":
                if (preview is not null) throw new BrowserTabUnavailableException("Open another tab to navigate outside a workspace preview.");
                await Page.GoToAsync(command.Url!, WaitUntilNavigation.DOMContentLoaded);
                break;
            case "back": await Page.GoBackAsync(new() { WaitUntil = [WaitUntilNavigation.DOMContentLoaded] }); break;
            case "forward": await Page.GoForwardAsync(new() { WaitUntil = [WaitUntilNavigation.DOMContentLoaded] }); break;
            case "reload": await Page.ReloadAsync(waitUntil: [WaitUntilNavigation.DOMContentLoaded]); break;
            case "show": await Page.BringToFrontAsync(); break;
            case "click":
            case "fill": await InteractAsync(command, approvedDocument, token); break;
            case "viewport":
                await Page.SetViewportAsync(new() { Width = command.Width!.Value, Height = command.Height!.Value });
                _fixedViewport = true;
                break;
            case "read": break;
            case "logs":
                lock (_logGate)
                    return new("Browser diagnostics", JsonSerializer.Serialize(new
                    {
                        tabId = Id, console = _console.ToArray(), failedRequests = _failures.ToArray(),
                    }));
            case "screenshot":
                var bytes = await Page.ScreenshotDataAsync(new() { Type = ScreenshotType.Png, FullPage = false });
                RequireSameDocument(approvedDocument);
                if (bytes.Length > 2 * 1024 * 1024)
                    throw new InvalidOperationException("The screenshot exceeds 2 MiB. Choose a smaller viewport.");
                var attachment = JsonSerializer.Serialize(new
                {
                    type = "sunder.tool-image.v1", mediaType = "image/png",
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes,
                });
                return new("Captured the visible browser tab", $"Viewport screenshot of tab {Id:D}.", attachment);
            default: throw new ArgumentException("Unknown tab action.");
        }
        if (command.Action is "open" or "preview" or "navigate" or "back" or "forward" or "reload")
            return await SnapshotAsync(DocumentReference);
        if (command.Action is "click" or "fill" && DocumentReference != approvedDocument)
            return new("The interaction navigated the tab. Read the new document.", JsonSerializer.Serialize(new { tab = Describe() }));
        return await SnapshotAsync(approvedDocument);
    }

    private async Task InteractAsync(BrowserCommand command, string approvedDocument, CancellationToken token)
    {
        // Pin the element, then verify the document again after resolving it.
        // Dispatch on that DOM node: tab-wide keyboard and coordinate input can
        // otherwise land in a different document if the user navigates.
        await using var handle = await Page.EvaluateFunctionHandleAsync("""
            selector => {
              const elements = document.querySelectorAll(selector);
              return elements.length === 1 && !elements[0].matches('input[type=file]') ? elements[0] : null;
            }
            """, command.Selector!);
        if (handle is not IElementHandle element) throw new ArgumentException("Select exactly one visible element. File uploads are unavailable.");
        RequireSameDocument(approvedDocument);
        token.ThrowIfCancellationRequested();
        var applied = await element.EvaluateFunctionAsync<bool>("""
            (el, action, value) => {
              if (!el.isConnected || !el.checkVisibility() || el.matches(':disabled,[aria-disabled=true]')) return false;
              el.scrollIntoView({block:'nearest', inline:'nearest'});
              if (action === 'click') {
                if (!(el instanceof HTMLElement)) return false;
                el.click();
                return true;
              }
              if (el.readOnly) return false;
              if (el instanceof HTMLInputElement && ['text','search','email','password','tel','url','number'].includes(el.type)
                  || el instanceof HTMLTextAreaElement || el instanceof HTMLSelectElement) {
                el.value = value;
              } else if (el.isContentEditable) {
                el.textContent = value;
              } else {
                return false;
              }
              el.dispatchEvent(new Event('input', {bubbles:true}));
              el.dispatchEvent(new Event('change', {bubbles:true}));
              return true;
            }
            """, command.Action, command.Text ?? "");
        if (!applied) throw new ArgumentException("The selected element is no longer available for that interaction.");
    }

    private async Task<BrowserOutput> SnapshotAsync(string document)
    {
        RequireSameDocument(document);
        // This expression is fixed. Page text is returned as data and cannot
        // invoke .NET or receive a package service reference.
        var content = await Page.EvaluateFunctionAsync<JsonElement>("""
            () => {
              const elements = [];
              const walker = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_ELEMENT);
              let visited = 0;
              while (walker.nextNode() && visited++ < 3000 && elements.length < 60) {
                const el = walker.currentNode;
                if (!el.matches('a[href],button,input:not([type=hidden]),textarea,select,[role=button],[contenteditable=true]') || !el.getClientRects().length) continue;
                const parts = [];
                for (let n = el; n && parts.length < 20; n = n.parentElement) {
                  if (n.id) { parts.unshift('#' + CSS.escape(n.id)); break; }
                  let i = 1;
                  for (let prev = n.previousElementSibling; prev; prev = prev.previousElementSibling)
                    if (prev.localName === n.localName) i++;
                  parts.unshift(CSS.escape(n.localName) + ':nth-of-type(' + i + ')');
                }
                elements.push({selector: parts.join(' > ').slice(0,512), kind: el.localName,
                  label: (el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || '').trim().slice(0,100),
                  disabled: el.matches(':disabled,[aria-disabled=true]')});
              }
              return {title: document.title.slice(0,256), text: (document.body?.innerText || '').slice(0,12000), elements};
            }
            """);
        RequireSameDocument(document);
        if (content.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
            _title = new(document, title.GetString()!);
        return new("Visible browser tab", JsonSerializer.Serialize(new { tab = Describe(), page = content }));
    }

    private void Record(Queue<string> queue, string message)
    {
        lock (_logGate)
        {
            if (queue.Count == 48) queue.Dequeue();
            queue.Enqueue(message.Length > 800 ? message[..800] : message);
        }
    }

    // Query parameters, fragments and credentials are not needed in the tab list or diagnostics.
    private static string SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.GetLeftPart(UriPartial.Path)
            : "about:blank";

    private sealed record DocumentTitle(string Document, string Text);
}

internal sealed record BrowserOutput(string Summary, string Content, string? Attachment = null, BrowserViewTarget? Target = null);

internal sealed class BrowserTabUnavailableException(string message) : InvalidOperationException(message);
