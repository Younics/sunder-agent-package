using Avalonia.Threading;
using Sunder.Generated.Packages.Younics_Ai_Agent_Tools_Browser_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Browser;

// One activation owns the native controls. Closing the panel detaches them;
// closing a tab, losing the Worker, or retiring this activation destroys them.
[SunderPackageCodeRole(SunderPackageCodeRole.App)]
internal sealed class BrowserPanelOpener(IBrowserSurfaceService surface, IPackageShellViewService shell,
    Lazy<IPackageNativeBrowser> browser) : IPackageAppActivationService, IAsyncDisposable
{
    private readonly IPackageNativeBrowser? _native = ResolveBrowser(browser);
    private BrowserTabSnapshot? _snapshot;
    private readonly Dictionary<Guid, BrowserPage> _pages = [];
    private readonly Dictionary<Guid, (Guid Tab, CancellationTokenSource Stop)> _pending = [];
    private readonly SemaphoreSlim _display = new(1, 1);
    private TaskCompletionSource<BrowserView> _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<Guid> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BrowserView? _view;
    private CancellationTokenSource? _activation;
    private Task _watch = Task.CompletedTask;
    private Guid _connection;
    private Guid? _selected;
    private readonly HashSet<Task> _operations = [];

    private static IPackageNativeBrowser? ResolveBrowser(Lazy<IPackageNativeBrowser> service)
    {
        if (OperatingSystem.IsBrowser()) return null;
        // The App bridge omits this optional service on a host without native tabs.
        try { return service.Value; }
        catch (InvalidOperationException) { return null; }
    }

    public void Start(CancellationToken activationCancellationToken)
    {
        if (_activation is not null) return;
        _activation = CancellationTokenSource.CreateLinkedTokenSource(activationCancellationToken);
        _watch = Dispatcher.UIThread.InvokeAsync(() => _native is null
            ? ObserveTabsAsync(_activation.Token) : WatchAsync(_activation.Token));
    }

    internal void Attach(BrowserView view)
    {
        if (_view is { } previous && previous != view) Detach(previous);
        _view = view;
        _attached.TrySetResult(view);
        Refresh();
    }

    internal void Detach(BrowserView view)
    {
        if (view != _view) return;
        view.ClearPage();
        _view = null;
        _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_selected is { } id) CancelTab(id);
    }

    internal BrowserPage? Current => _selected is { } id ? _pages.GetValueOrDefault(id) : null;

    internal void Select(Guid id, bool user = true)
    {
        if (!_pages.ContainsKey(id)) return;
        if (user && _selected is { } previous && previous != id) CancelTab(previous);
        _selected = id;
        Refresh();
    }

    internal void Refresh()
    {
        if (_native is null) _view?.DisplayRemote(_snapshot);
        else _view?.Display(_pages.Values, Current);
    }

    private async Task ObserveTabsAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await foreach (var update in surface.ObserveTabsAsync(token))
                    {
                        token.ThrowIfCancellationRequested();
                        _snapshot = update;
                        Refresh();
                    }
                }
                catch (SunderRpcException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                _snapshot = null;
                Refresh();
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _snapshot = null;
            Refresh();
            try { await Task.WhenAll(_operations.ToArray()); }
            catch (Exception) { /* Observed by ObserveAsync. */ }
        }
    }

    internal void StopAction(BrowserTabActivity activity)
    {
        if (activity.StoppableAction is not { } action || _snapshot?.Tabs.Contains(activity) != true
            || _activation is not { IsCancellationRequested: false } lifetime) return;
        Track(StopAsync(activity.Tab.Target, action, lifetime.Token));
    }

    private async Task StopAsync(BrowserViewTarget target, Guid action, CancellationToken token)
    {
        if (!await surface.StopActionAsync(target, action, token))
            _view?.ShowError("This action has already ended or the page has changed.");
    }

    internal void Track(Task operation)
    {
        _operations.Add(operation);
        _ = ObserveAsync(operation);
    }

    private async Task ObserveAsync(Task operation)
    {
        try { await operation; }
        catch (OperationCanceledException) { }
        catch (Exception) { _view?.ShowError("Browser could not finish this operation."); }
        finally { _operations.Remove(operation); }
    }

    private async Task WatchAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var id = Guid.NewGuid();
                using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    await foreach (var request in surface.WatchAsync(id, token))
                    {
                        token.ThrowIfCancellationRequested();
                        if (request.Action == "connected" && request.RequestId == id)
                        {
                            _connection = id;
                            _connected.TrySetResult(id);
                            continue;
                        }
                        if (_connection != id) break;
                        if (request.Action == "cancel")
                        {
                            if (_pending.TryGetValue(request.RequestId, out var item) && item.Tab == request.Target.TabId)
                                item.Stop.Cancel();
                        }
                        else if (request.Action == "retire")
                        {
                            CancelTab(request.Target.TabId);
                            if (_pages.TryGetValue(request.Target.TabId, out var page) && page.Session == request.Target.SessionId)
                                Track(RemoveAsync(page));
                        }
                        else if (!_pending.ContainsKey(request.RequestId))
                            Track(DispatchAsync(id, request, session.Token));
                    }
                }
                catch (SunderRpcException error) when (error.IsAppStopping) { return; }
                catch (SunderRpcException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                finally
                {
                    var connected = _connection == id;
                    _connection = Guid.Empty;
                    if (connected)
                        _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await session.CancelAsync();
                    // An initial Chat link waits for the first successful watch.
                    // Do not make reconnect depend on that same link finishing.
                    if (connected || token.IsCancellationRequested)
                    {
                        try { await Task.WhenAll(_operations.ToArray()); }
                        catch (Exception) { /* Observed by ObserveAsync. */ }
                        await Task.WhenAll(_pages.Values.ToArray().Select(RemoveAsync));
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task DispatchAsync(Guid connection, BrowserRequest request, CancellationToken lifetime)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        var target = request.Target;
        var token = stop.Token;
        _pending.Add(request.RequestId, (target.TabId, stop));
        var creating = request.Action is "open" or "preview";
        var preview = request.Action == "preview";
        BrowserPage? page = null;
        BrowserReply reply;
        try
        {
            // The stream reader stays free to deliver cancellation while the
            // tab is attaching, navigating, evaluating or taking a screenshot.
            await _display.WaitAsync(token);
            try
            {
                if (!request.UserLink && (request.Action is "open" or "preview" or "show" || _view is null)
                    && !await shell.OpenViewPanelAsync(BrowserView.ViewId, new Dictionary<string, string?>
                    {
                        ["sessionId"] = target.SessionId.ToString("D"), ["tabId"] = target.TabId.ToString("D"),
                    }, token)) throw new InvalidOperationException();
                var view = await _attached.Task.WaitAsync(token);
                if (creating)
                {
                    var native = await _native!.CreateTabAsync(token);
                    page = new BrowserPage(this, native, target, preview, request.UserLink);
                    _pages.Add(target.TabId, page);
                    if (preview)
                    {
                        await using var content = await surface.ReadPreviewAsync(connection, request.RequestId, token);
                        var local = await BrowserContent.ReadAsync<BrowserLocalContent>(content, token);
                        page.Entry = await native.SetLocalContentAsync(local.Entry, local.Files, token);
                    }
                }
                else if (!_pages.TryGetValue(target.TabId, out page) || page.Session != target.SessionId
                    || page.UserLink != request.UserLink) throw new InvalidOperationException();
                token.ThrowIfCancellationRequested();
                if (view != _view || page.Closed || page.Native.DocumentRevision != target.Revision || page.Native.IsNavigating)
                    throw new InvalidOperationException();
                if (request.Action == "close")
                {
                    var closed = page.State;
                    await RemoveAsync(page);
                    reply = new(request.RequestId, closed, "Closed the browser tab", target.TabId.ToString("D"));
                }
                else
                {
                    if (creating) page.PreviousTabId = _selected;
                    Select(page.Id, user: false);
                    await view.EnsureDisplayedAsync(page, token);
                    reply = await page.ExecuteAsync(request, token);
                }
            }
            finally { _display.Release(); }
        }
        catch (Exception)
        {
            // Native errors can contain addresses, input values and document content.
            reply = new(request.RequestId, page?.State ?? new(target, "", preview, null), null, null);
        }
        finally { _pending.Remove(request.RequestId); }

        var accepted = false;
        try
        {
            if (_connection != connection) return;
            // Take Back can arrive while native input is being restored, after
            // the action succeeded. Keep its result and revoke queued approvals.
            if (token.IsCancellationRequested) reply = reply with { Revoked = true };
            await using var content = BrowserContent.Encode(reply);
            accepted = await surface.CompleteAsync(connection, content, lifetime);
        }
        finally
        {
            if (creating && page is not null && (!accepted || reply.Summary is null))
            {
                var visible = Current == page;
                await RemoveAsync(page);
                if (visible && !token.IsCancellationRequested && _connection == connection)
                    _view?.ShowError(preview ? "Could not open the workspace preview." : "Could not load the requested page.");
            }
            else if (page is not null && !page.Closed)
            {
                page.Ready = true;
                if (page.State != reply.Tab) Changed(page);
                Refresh();
            }
        }
    }

    internal void Changed(BrowserPage page)
    {
        Refresh();
        if (!page.Ready || page.Closed || page.Native.IsAutomating || page.Native.IsNavigating || _connection == Guid.Empty) return;
        if (Current == page && page.Native.Address is null)
            _view?.ShowError("The page did not finish loading.");
        if (!_pending.Values.Any(item => item.Tab == page.Id))
            Track(surface.ReportAsync(_connection, page.State, false, _activation!.Token).AsTask());
    }

    private void CancelTab(Guid id)
    {
        foreach (var item in _pending.Values.Where(item => item.Tab == id).ToArray()) item.Stop.Cancel();
    }

    internal async Task TakeBackAsync(BrowserPage page)
    {
        CancelTab(page.Id);
        await page.Native.TakeBackControlAsync();
    }

    internal async Task CloseAsync(Guid id)
    {
        if (!_pages.TryGetValue(id, out var page)) return;
        var connection = _connection;
        CancelTab(id);
        var state = page.State;
        await RemoveAsync(page);
        if (connection != Guid.Empty && connection == _connection)
            await surface.ReportAsync(connection, state, true, _activation!.Token);
    }

    private async Task RemoveAsync(BrowserPage page)
    {
        if (!_pages.Remove(page.Id)) return;
        if (_selected == page.Id)
            _selected = !page.Ready && page.PreviousTabId is { } previous && _pages.ContainsKey(previous)
                ? previous : _pages.Values.LastOrDefault()?.Id;
        Refresh();
        await page.DisposeAsync();
    }

    internal void OpenLink(string url)
    {
        if (_native is null || !BrowserContent.IsWebsite(url) || _activation is null) return;
        Track(OpenLinkAsync(url, _activation.Token));
    }

    private async Task OpenLinkAsync(string url, CancellationToken token)
    {
        // A Chat link can be the first navigation as the App publishes its
        // activation. Wait for the owner stream before sending the link once.
        var connection = await _connected.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        if (connection != _connection) return;
        await surface.OpenLinkAsync(url, token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_activation is null) return;
        await _activation.CancelAsync().ConfigureAwait(false);
        await _watch.ConfigureAwait(false);
        _activation.Dispose();
        _activation = null;
    }
}
