using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Sunder.Package.Agent.Tools.Browser;

// The Worker owns permission references and the bounded reopen list. The App
// owns the native documents. Never replay a command across an App connection.
public sealed class BrowserTabs : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Tab> _tabs = [];
    private readonly List<ClosedPage> _closed = [];
    private readonly Guid _userTabs = Guid.NewGuid();
    private Connection? _connection;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    private sealed record ClosedPage(Guid Session, Guid Id, string Url, string Reference);
    private sealed class Connection(Guid id)
    {
        internal Guid Id { get; } = id;
        internal Channel<BrowserRequest> Requests { get; } = Channel.CreateBounded<BrowserRequest>(128);
    }

    private sealed class Tab(BrowserViewTab view)
    {
        internal BrowserViewTab View = view;
        internal bool Ready;
        internal Pending? Running;
        internal long ControlGeneration;
        internal readonly SemaphoreSlim Actions = new(1, 1);
        internal string Reference => $"browser:{View.Target.TabId:D}:{View.Target.Revision}:{ControlGeneration}";
    }

    private sealed class Pending(BrowserRequest request, BrowserLocalContent? preview, CancellationToken caller)
    {
        internal BrowserRequest Request { get; } = request;
        internal BrowserLocalContent? Preview { get; } = preview;
        internal CancellationToken Caller { get; } = caller;
        internal bool Dispatched;
        internal bool StopRequested;
        internal TaskCompletionSource<BrowserReply?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal bool IsConnected { get { lock (_gate) return _connection is not null; } }

    // Observers share a single invalidation signal. A slow observer receives
    // the latest state without ever reading from the Desktop command queue.
    internal async IAsyncEnumerable<BrowserTabSnapshot> ObserveAsync([EnumeratorCancellation] CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            BrowserTabSnapshot snapshot;
            Task changed;
            lock (_gate)
            {
                if (_disposed) yield break;
                snapshot = new(_connection is not null, _tabs.Values.Where(tab => tab.Ready)
                    .Select(tab => new BrowserTabActivity(PublicTab(tab), StoppableAction(tab))).ToArray());
                changed = _changed.Task;
            }
            yield return snapshot;
            await changed.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void Changed()
    {
        _changed.TrySetResult();
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static BrowserViewTab PublicTab(Tab tab)
        => tab.View with { Address = BrowserContent.PublicAddress(tab.View.Address) };

    private static Guid? StoppableAction(Tab tab)
        => tab.Ready && tab.Running is { Dispatched: true, StopRequested: false } pending
            && !pending.Result.Task.IsCompleted && !pending.Request.UserLink && pending.Request.Action != "close"
            && pending.Request.Target == tab.View.Target ? pending.Request.RequestId : null;

    internal bool StopAction(BrowserViewTarget target, Guid actionId)
    {
        lock (_gate)
        {
            if (Find(target.SessionId, target.TabId) is not { } tab || tab.View.Target != target
                || StoppableAction(tab) != actionId) return false;
            var pending = tab.Running!;
            pending.StopRequested = true;
            Send(new(actionId, target, "cancel", false));
            Changed();
            return true;
        }
    }

    internal async IAsyncEnumerable<BrowserRequest> WatchAsync(Guid connectionId, [EnumeratorCancellation] CancellationToken token)
    {
        var connection = new Connection(connectionId);
        lock (_gate)
        {
            if (_disposed || _connection is not null || connectionId == Guid.Empty) throw BrowserSurfaceService.Unavailable();
            _connection = connection;
            Changed();
        }
        try
        {
            yield return new(connectionId, new(Guid.Empty, Guid.Empty, 0), "connected", false);
            await foreach (var request in connection.Requests.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                // Completing a channel still permits draining its buffer. Never
                // deliver queued work after disconnect, cancellation or removal.
                lock (_gate)
                {
                    if (_connection != connection) yield break;
                    if (request.Action is not ("cancel" or "retire"))
                    {
                        if (!_tabs.TryGetValue(request.Target.TabId, out var tab) || tab.Running is not { } pending
                            || pending.Request != request || pending.Result.Task.IsCompleted || pending.Caller.IsCancellationRequested) continue;
                        pending.Dispatched = true;
                        if (StoppableAction(tab).HasValue) Changed();
                    }
                }
                yield return request;
            }
        }
        finally
        {
            lock (_gate)
                if (_connection == connection) Disconnect();
        }
    }

    private void Disconnect()
    {
        _connection?.Requests.Writer.TryComplete();
        _connection = null;
        foreach (var tab in _tabs.Values) tab.Running?.Result.TrySetResult(null);
        _tabs.Clear();
        Changed();
    }

    private void Send(BrowserRequest request)
    {
        if (_connection?.Requests.Writer.TryWrite(request) == true) return;
        Disconnect();
        throw new InvalidOperationException("Open the Browser view in the Sunder desktop app and try again.");
    }

    internal IReadOnlyList<BrowserViewTab> ListViewTabs()
    {
        lock (_gate) return _tabs.Values.Where(tab => tab.Ready).Select(PublicTab).ToArray();
    }

    internal BrowserLocalContent? Preview(Guid connectionId, Guid requestId)
    {
        lock (_gate) return _connection?.Id == connectionId
            ? _tabs.Values.FirstOrDefault(tab => tab.Running?.Request.RequestId == requestId)?.Running?.Preview : null;
    }

    internal bool Complete(Guid connectionId, BrowserReply reply)
    {
        lock (_gate)
        {
            if (_connection?.Id != connectionId || !Matches(reply.Tab, out var tab)
                || tab.Running is not { Dispatched: true } pending || pending.Request.RequestId != reply.RequestId) return false;
            // A native action can finish before the Desktop reads cancel.
            // Keep its receipt and fence same-document approvals in either case.
            if (pending.StopRequested) reply = reply with { Revoked = true };
            if (!pending.Result.TrySetResult(reply)) return false;
            // A cancelled caller still needs the document revision established
            // while draining. Later approvals must bind to that document.
            if (reply.Tab.Target.Revision >= tab.View.Target.Revision) tab.View = reply.Tab;
            // A hand-back can leave the exact same document displayed. Fence
            // commands already waiting on Actions as well as deferred approvals.
            if (reply.Revoked) tab.ControlGeneration++;
            // A successful close has already destroyed the native control, even
            // if the original caller stopped waiting just before completion.
            if (pending.Request.Action == "close" && reply is { Summary: not null, Content: not null })
                Remove(tab, remember: true);
            else if (tab.Ready) Changed();
            return true;
        }
    }

    internal bool Report(Guid connectionId, BrowserViewTab view, bool closed)
    {
        lock (_gate)
        {
            if (_connection?.Id != connectionId || !Matches(view, out var tab)) return false;
            if (!closed && ((!tab.Ready && tab.Running?.Result.Task.IsCompleted != true)
                || view.Target.Revision < tab.View.Target.Revision)) return false;
            if (view.Target.Revision >= tab.View.Target.Revision) tab.View = view;
            if (closed) Remove(tab, remember: tab.Ready);
            else if (tab.Ready) Changed();
            return true;
        }
    }

    private bool Matches(BrowserViewTab view, out Tab tab)
        => _tabs.TryGetValue(view.Target.TabId, out tab!) && tab.View.Target.SessionId == view.Target.SessionId
            && view.IsPreview == tab.View.IsPreview;

    internal async Task<BrowserViewTarget> OpenLinkAsync(string url, CancellationToken token)
    {
        var command = new BrowserCommand("open", Url: url);
        command.Validate();
        return (await ExecuteAsync(_userTabs, command, null, [], token)).Target!;
    }

    internal Task<(string? Reference, string? ReopenOrigin)> ResolveTargetAsync(Guid session, Guid id, bool allowReopen, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            (string?, string?) result = default;
            if (Find(session, id) is { } open) result = (open.Reference, null);
            else if (allowReopen && _closed.Find(page => page.Session == session && page.Id == id) is { } closed)
                result = (closed.Reference, new Uri(closed.Url).GetLeftPart(UriPartial.Authority));
            return Task.FromResult(result);
        }
    }

    private Tab? Find(Guid session, Guid id) => _tabs.TryGetValue(id, out var tab) && tab.Ready
        && tab.View.Target.SessionId == session ? tab : null;

    internal async Task<BrowserOutput> ExecuteAsync(Guid session, BrowserCommand command, BrowserPreview? preview,
        IReadOnlyList<string> approvedReferences, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (session == Guid.Empty) throw new ArgumentException("A current session is required.");
        Tab tab;
        bool creating;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (command.Action == "tabs")
                return new("Browser tabs in this session", JsonSerializer.Serialize(_tabs.Values
                    .Where(t => t.Ready && t.View.Target.SessionId == session).Select(t => new
                    {
                        tabId = t.View.Target.TabId, url = BrowserContent.PublicAddress(t.View.Address), preview = t.View.IsPreview,
                    })));
            var current = command.TabId is { } id ? Find(session, id) : null;
            ClosedPage? reopening = null;
            if (command.Action == "show" && current is null)
            {
                reopening = _closed.Find(page => page.Session == session && page.Id == command.TabId);
                if (reopening is null || !approvedReferences.Contains(reopening.Reference, StringComparer.Ordinal))
                    throw new InvalidOperationException("That tab is no longer available. Use open with the original URL, or preview for a workspace file.");
                command = new("open", Url: reopening.Url);
                command.Validate();
            }
            creating = command.Action is "open" or "preview";
            if (creating)
            {
                if (_tabs.Count >= 32 || _tabs.Values.Count(t => t.View.Target.SessionId == session) >= 8)
                    throw new InvalidOperationException("Close an existing browser tab before opening another.");
                tab = new(new(new(session, Guid.NewGuid(), 0), "", preview is not null, null));
                _tabs.Add(tab.View.Target.TabId, tab);
                if (reopening is not null) _closed.Remove(reopening);
            }
            else tab = current ?? throw new InvalidOperationException("That browser tab is not open in this session.");
        }

        await tab.Actions.WaitAsync(creating ? CancellationToken.None : token);
        try
        {
            Pending pending;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!Matches(tab.View, out _) || !creating && !approvedReferences.Contains(tab.Reference, StringComparer.Ordinal))
                    throw new InvalidOperationException("The page or control of the tab changed. Request this action again.");
                if (tab.View.IsPreview && command.Action == "navigate")
                    throw new InvalidOperationException("Open another tab to navigate outside a workspace preview.");
                var input = command.Action == "press" ? command.Key ?? string.Join(' ', command.Keys!) : command.Text;
                pending = tab.Running = new(new(Guid.NewGuid(), tab.View.Target, command.Action, session == _userTabs,
                    command.Url, command.Selector, input, command.Width, command.Height), preview?.Snapshot, token);
                Send(pending.Request);
            }

            BrowserReply? reply;
            try { reply = await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(35), token); }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException)
            {
                lock (_gate)
                {
                    if (!pending.Dispatched) pending.Result.TrySetResult(null);
                    else if (!pending.StopRequested && Matches(tab.View, out _))
                        Send(new(pending.Request.RequestId, pending.Request.Target, "cancel", pending.Request.UserLink));
                }
                // Do not admit the next operation until the App has drained its native callbacks.
                try { await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { lock (_gate) Retire(tab); }
                throw;
            }
            lock (_gate)
            {
                if (reply is null || command.Action != "close" && (!Matches(tab.View, out _) || reply.Tab.Target.Revision < tab.View.Target.Revision))
                    throw new InvalidOperationException("The browser tab changed before the operation completed.");
                if (reply.Summary is null || reply.Content is null)
                    throw new InvalidOperationException(reply.Revoked
                        ? "Control of the Sunder tab ended. Stop and wait for the user before continuing."
                        : command.Action switch
                        {
                            "screenshot" => "Sunder could not capture the visible tab. Use read on the same tab, or set a smaller viewport and retry the screenshot.",
                            "press" => "Key input stopped. Use read to check the current page before sending any more keys.",
                            "click" or "fill" => "Use read to check the current tab and choose one visible, enabled element.",
                            _ => "The Browser action stopped. Check tabs in Sunder and read the current page.",
                        });
                if (!tab.Ready && command.Action != "close")
                {
                    tab.Ready = true;
                    Changed();
                }
                return new(reply.Summary, reply.Content, reply.Attachment, tab.View.Target);
            }
        }
        catch
        {
            if (creating) lock (_gate)
            {
                if (tab.Running is { Dispatched: true }) Retire(tab);
                else Remove(tab, remember: false);
            }
            throw;
        }
        finally
        {
            lock (_gate) tab.Running = null;
            tab.Actions.Release();
        }
    }

    private void Remove(Tab tab, bool remember)
    {
        var target = tab.View.Target;
        _tabs.Remove(target.TabId);
        if (tab.Ready) Changed();
        tab.Running?.Result.TrySetResult(null);
        if (remember && target.SessionId != _userTabs && !tab.View.IsPreview && BrowserContent.IsWebsite(tab.View.Address))
        {
            if (_closed.Count == 32) _closed.RemoveAt(0);
            _closed.Add(new(target.SessionId, target.TabId, tab.View.Address, $"browser:reopen:{Guid.NewGuid():N}"));
        }
    }

    private void Retire(Tab tab)
    {
        if (!Matches(tab.View, out _)) return;
        Remove(tab, remember: false);
        Send(new(Guid.NewGuid(), tab.View.Target, "retire", false));
    }

    internal Task DeleteSessionAsync(Guid session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _closed.RemoveAll(page => page.Session == session);
            foreach (var tab in _tabs.Values.Where(t => t.View.Target.SessionId == session).ToArray()) Retire(tab);
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            Disconnect();
            _closed.Clear();
        }
        return ValueTask.CompletedTask;
    }
}

internal sealed record BrowserOutput(string Summary, string Content, string? Attachment = null, BrowserViewTarget? Target = null);
