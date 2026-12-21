using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Tools.Browser;

[SunderPackageCodeRole(SunderPackageCodeRole.App)]
internal sealed class BrowserPage : IAsyncDisposable
{
    private readonly BrowserPanelOpener _panel;
    private readonly BrowserViewTarget _target;
    private readonly bool _preview;
    private string? _title;
    private string? _lastRead;
    private long _titleRevision;
    internal IPackageNativeBrowserTab Native { get; }
    internal Guid Id => _target.TabId;
    internal Guid Session => _target.SessionId;
    internal bool UserLink { get; }
    internal Uri? Entry { get; set; }
    internal Guid? PreviousTabId { get; set; }
    internal bool Ready { get; set; }
    internal bool Closed { get; private set; }
    internal (int Width, int Height)? Size { get; private set; }
    internal BrowserViewTab State => new(_target with { Revision = Native.DocumentRevision },
        _preview ? "Workspace preview" : Native.Address?.AbsoluteUri ?? "", _preview,
        Native.DocumentRevision == _titleRevision ? _title : null);

    internal BrowserPage(BrowserPanelOpener panel, IPackageNativeBrowserTab native, BrowserViewTarget target,
        bool preview, bool userLink)
    {
        _panel = panel;
        _target = target;
        _preview = preview;
        UserLink = userLink;
        Native = native;
        native.StateChanged += Changed;
        native.NewTabRequested += OpenLink;
    }

    private void Changed(object? sender, EventArgs args) => _panel.Changed(this);
    private void OpenLink(Uri uri)
    {
        if (!Closed && !_preview && !Native.IsAutomating) _panel.OpenLink(uri.AbsoluteUri);
    }

    internal Task<BrowserReply> ExecuteAsync(BrowserRequest request, CancellationToken token)
        => Native.AutomateAsync(async (owner, stop) =>
        {
            var revision = request.Target.Revision;
            if (Closed || Native.DocumentRevision != revision || Native.IsNavigating || request.Target.SessionId != Session
                || request.Target.TabId != Id || UserLink && request.Action != "open") throw new InvalidOperationException();
            switch (request.Action)
            {
                case "preview" when _preview && Entry is not null:
                    await owner.NavigateAsync(Entry);
                    break;
                case "open" or "navigate" when !_preview && BrowserContent.IsWebsite(request.Url):
                    await owner.NavigateAsync(new Uri(request.Url!));
                    break;
                case "back" or "forward" or "reload":
                    if (!await owner.NavigateHistoryAsync(revision, request.Action switch
                    {
                        "back" => PackageBrowserHistoryAction.Back,
                        "forward" => PackageBrowserHistoryAction.Forward,
                        _ => PackageBrowserHistoryAction.Reload,
                    })) throw new InvalidOperationException();
                    break;
                case "show" or "read": break;
                case "viewport" when request.Width is >= 200 and <= 2048 && request.Height is >= 200 and <= 2048:
                    Size = (request.Width.Value, request.Height.Value);
                    _panel.Refresh();
                    Native.View.UpdateLayout();
                    break;
                case "click" or "fill" or "press":
                    try
                    {
                        var inputs = request.Action == "press" ? request.Text?.Split(' ') ?? [] : [request.Text ?? ""];
                        if (request.Action == "press" && (inputs.Length is < 1 or > 16 || !inputs.All(BrowserContent.IsPageKey)))
                            throw new InvalidOperationException();
                        foreach (var input in inputs)
                        {
                            stop.ThrowIfCancellationRequested();
                            // Each dispatch resolves its target on the approved document.
                            // Selector and input become JSON values, never source.
                            var arguments = JsonSerializer.Serialize(new[] { request.Selector, request.Action, input });
                            if (await owner.EvaluateAsync(revision, $"({Interact})(...{arguments})") != "true")
                                throw new InvalidOperationException();
                            // Let the page render between presses. Do not replay
                            // input if the document changed or control was revoked.
                            if (request.Action == "press") await Task.Delay(160, stop);
                        }
                        // Keep the follow-up read on the approved document. Native
                        // navigation can invalidate either evaluation mid-flight.
                        return await SnapshotAsync(owner, request.RequestId, revision);
                    }
                    catch (Exception) when (!stop.IsCancellationRequested && !Closed &&
                        (Native.IsNavigating || Native.DocumentRevision != revision))
                    {
                        return new BrowserReply(request.RequestId, State,
                            "The tab navigated during the interaction. Read the new document before taking another action.",
                            JsonSerializer.Serialize(new { tab = Describe() }));
                    }
                case "logs":
                    var logs = await EvaluateAsync(owner, revision, Diagnostics);
                    return new BrowserReply(request.RequestId, State, "Browser diagnostics", JsonSerializer.Serialize(new
                    {
                        tabId = Id, console = logs.GetProperty("console"), failedRequests = logs.GetProperty("failedRequests"),
                    }));
                case "screenshot":
                    var bytes = await CaptureAsync(owner, revision, stop);
                    var note = revision == _titleRevision && _lastRead is { Length: > 0 }
                        ? $"Last page read: {_lastRead}" : "No page text recorded for this document.";
                    return new BrowserReply(request.RequestId, State, "Captured the visible browser tab", note,
                        JsonSerializer.Serialize(new
                        {
                            type = "sunder.tool-image.v1", mediaType = "image/png",
                            sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes,
                        }));
                default: throw new InvalidOperationException();
            }
            stop.ThrowIfCancellationRequested();
            return await SnapshotAsync(owner, request.RequestId, Native.DocumentRevision);
        }, token);

    private static async Task<byte[]> CaptureAsync(IPackageNativeBrowserAutomation owner, long revision, CancellationToken token)
    {
        const int limit = 2 * 1024 * 1024;
        try
        {
            var png = await owner.CaptureAsync(revision);
            if (png.Length is > 0 and <= limit) return png;
        }
        catch (InvalidDataException) when (!token.IsCancellationRequested)
        {
            // A native encoder can reject a detailed frame before returning bytes.
        }
        token.ThrowIfCancellationRequested();
        var smaller = await owner.CaptureAsync(revision, 640);
        return smaller.Length is > 0 and <= limit ? smaller : throw new InvalidDataException();
    }

    private async Task<BrowserReply> SnapshotAsync(IPackageNativeBrowserAutomation owner, Guid requestId, long revision)
    {
        var page = await EvaluateAsync(owner, revision, UserLink ? "({title:document.title.slice(0,256)})" : Snapshot);
        _title = page.GetProperty("title").GetString();
        _lastRead = UserLink ? null : PageNote(page.GetProperty("text").GetString(), _title);
        _titleRevision = revision;
        return new BrowserReply(requestId, State, "Visible browser tab",
            UserLink ? "" : JsonSerializer.Serialize(new { tab = Describe(), page }));
    }

    // Reuse the approved observation. A screenshot must not depend on another
    // script round trip, and an earlier read need not describe every pixel.
    private static string PageNote(string? text, string? title)
    {
        const int limit = 160;
        var note = new StringBuilder(limit);
        foreach (var c in (string.IsNullOrWhiteSpace(text) ? title : text) ?? "")
        {
            if (note.Length == limit)
            {
                note.Length--;
                if (char.IsHighSurrogate(note[^1])) note.Length--;
                return note.Append('…').ToString();
            }
            if (char.IsWhiteSpace(c))
            {
                if (note.Length > 0 && note[^1] != ' ') note.Append(' ');
            }
            else if (!char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format) note.Append(c);
        }
        return note.ToString().TrimEnd();
    }

    private object Describe() => new { tabId = Id, url = BrowserContent.PublicAddress(State.Address), preview = _preview };

    private static async Task<JsonElement> EvaluateAsync(IPackageNativeBrowserAutomation owner, long revision, string expression)
    {
        var json = await owner.EvaluateAsync(revision, expression);
        if (json is not { Length: > 0 and <= 384 * 1024 }) throw new InvalidDataException();
        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    private const string Interact = """
        (selector, action, value) => {
          const matches = action === 'press' && selector === null
            ? [document.activeElement || document.body || document.documentElement] : document.querySelectorAll(selector);
          if (matches.length !== 1) return false;
          const el = matches[0];
          if (!el.isConnected || !el.getClientRects().length || getComputedStyle(el).visibility !== 'visible' ||
              el.matches('input[type=file],:disabled,[aria-disabled=true]')) return false;
          if (action === 'press') {
            if (el.matches('iframe,frame,object,embed')) return false;
            const key = value === 'Space' ? ' ' : value;
            const code = value.length > 1 ? value : (/\d/.test(value) ? 'Digit' : 'Key') + value.toUpperCase();
            const legacy = {ArrowLeft:37, ArrowUp:38, ArrowRight:39, ArrowDown:40, Enter:13, Escape:27, Space:32};
            const number = legacy[value] || value.toUpperCase().charCodeAt(0);
            for (const type of ['keydown','keyup']) {
              const event = new KeyboardEvent(type, {key, code, bubbles:true, cancelable:true, composed:true, view:window});
              // Older page listeners use these read-only fields, which synthetic
              // keyboard events otherwise leave at zero on WebKit.
              Object.defineProperties(event, {which:{value:number}, keyCode:{value:number}});
              el.dispatchEvent(event);
            }
            return true;
          }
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
          } else return false;
          el.dispatchEvent(new Event('input', {bubbles:true}));
          el.dispatchEvent(new Event('change', {bubbles:true}));
          return true;
        }
        """;

    // All observations are local to this document and treated as untrusted.
    // No message port, RPC reference or callback to managed code is exposed.
    private const string Diagnostics = """
        (() => {
          const key = Symbol.for('browser.page.diagnostics');
          if (!window[key]) {
            const state = window[key] = {console:[],failedRequests:[]};
            const record = (list, text) => {
              if (list.length >= 48) list.shift();
              list.push(text.slice(0,800));
            };
            for (const method of ['log','info','warn','error','debug']) {
              const original = console[method];
              console[method] = function(...args) {
                try { record(state.console, method + ': ' + args.map(String).join(' ')); } catch {}
                return original.apply(this,args);
              };
            }
            addEventListener('error', e => {
              if (e.message) record(state.console,'pageerror: ' + e.message);
              else {
                try {
                  const url = new URL(e.target.src || e.target.href);
                  record(state.failedRequests, url.origin + url.pathname);
                } catch {}
              }
            }, true);
            if (window.PerformanceObserver) {
              try {
                new PerformanceObserver(list => {
                  for (const item of list.getEntries()) if (item.responseStatus >= 400) {
                    const url = new URL(item.name);
                    record(state.failedRequests, 'HTTP ' + item.responseStatus + ': ' + url.origin + url.pathname);
                  }
                }).observe({type:'resource', buffered:true});
              } catch {}
            }
          }
          return window[key];
        })()
        """;

    private const string Snapshot = """
        (() => {
          try {
        """ + Diagnostics + """
          } catch {}
          const elements = [], numbers = [];
          const walker = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_ELEMENT);
          let visited = 0;
          while (walker.nextNode() && visited++ < 3000 && elements.length < 60) {
            const el = walker.currentNode;
            // Preserve positions for numeric displays whose visual order
            // differs from DOM order (scores, charts and game boards).
            if (numbers.length < 64 && !el.childElementCount && !el.matches('script,style,noscript')) {
              const value = el.textContent.trim();
              if (/^\d{1,12}$/.test(value) && getComputedStyle(el).visibility === 'visible') {
                const rect = el.getBoundingClientRect();
                if (rect.width && rect.height && rect.bottom > 0 && rect.right > 0 && rect.left < innerWidth && rect.top < innerHeight)
                  numbers.push({value,x:Math.round(rect.left+rect.width/2),y:Math.round(rect.top+rect.height/2)});
              }
            }
            if (!el.matches('a[href],button,input:not([type=hidden]),textarea,select,[role=button],[contenteditable=true]') || !el.getClientRects().length) continue;
            const parts = [];
            for (let n = el; n && parts.length < 20; n = n.parentElement) {
              if (n.id) { parts.unshift('#' + CSS.escape(n.id)); break; }
              let i = 1;
              for (let prev = n.previousElementSibling; prev; prev = prev.previousElementSibling)
                if (prev.localName === n.localName) i++;
              parts.unshift(CSS.escape(n.localName) + ':nth-of-type(' + i + ')');
            }
            elements.push({selector:parts.join(' > ').slice(0,512), kind:el.localName,
              label:(el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || '').trim().slice(0,100),
              disabled:el.matches(':disabled,[aria-disabled=true]')});
          }
          return {title:document.title.slice(0,256), text:(document.body?.innerText || '').slice(0,12000), elements, numbers};
        })()
        """;

    public ValueTask DisposeAsync()
    {
        Closed = true;
        Native.StateChanged -= Changed;
        Native.NewTabRequested -= OpenLink;
        return Native.DisposeAsync();
    }
}
