using System.Security.Cryptography;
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
                case "click" or "fill":
                    // Resolve and dispatch on one node in a single evaluation.
                    // Selector and field text become JSON values, never source.
                    var arguments = JsonSerializer.Serialize(new[] { request.Selector, request.Action, request.Text ?? "" });
                    try
                    {
                        if (await owner.EvaluateAsync(revision, $"({Interact})(...{arguments})") != "true")
                            throw new InvalidOperationException();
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
                    var bytes = await owner.CaptureAsync(revision);
                    if (bytes.Length is 0 or > 2 * 1024 * 1024) throw new InvalidOperationException();
                    return new BrowserReply(request.RequestId, State, "Captured the visible browser tab", $"Viewport screenshot of tab {Id:D}.",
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

    private async Task<BrowserReply> SnapshotAsync(IPackageNativeBrowserAutomation owner, Guid requestId, long revision)
    {
        var page = await EvaluateAsync(owner, revision, UserLink ? "({title:document.title.slice(0,256)})" : Snapshot);
        _title = page.GetProperty("title").GetString();
        _titleRevision = revision;
        return new BrowserReply(requestId, State, "Visible browser tab",
            UserLink ? "" : JsonSerializer.Serialize(new { tab = Describe(), page }));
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
          const matches = document.querySelectorAll(selector);
          if (matches.length !== 1) return false;
          const el = matches[0];
          if (!el.isConnected || !el.getClientRects().length || getComputedStyle(el).visibility !== 'visible' ||
              el.matches('input[type=file],:disabled,[aria-disabled=true]')) return false;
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
            elements.push({selector:parts.join(' > ').slice(0,512), kind:el.localName,
              label:(el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || '').trim().slice(0,100),
              disabled:el.matches(':disabled,[aria-disabled=true]')});
          }
          return {title:document.title.slice(0,256), text:(document.body?.innerText || '').slice(0,12000), elements};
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
