using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Runtime;

internal sealed partial class AgentAppRuntimeGateway
{
    private AgentChatSelection? _activeSelection;

    public async Task<AgentChatSnapshotProjection> LoadChatSnapshotAsync(
        AgentChatSnapshotRequest request,
        CancellationToken cancellationToken = default,
        Task? openingNavigation = null)
    {
        int generation;
        bool hadActiveSnapshot;
        lock (_observationLock)
        {
            hadActiveSnapshot = _activeChatSnapshotRequest is not null;
            generation = ++_chatSnapshotLoadGeneration;
            _pendingChatSnapshotRequest = null;
            _pendingChatSnapshot = null;
        }
        PauseObservingChanges();

        try
        {
            // Only the first compact page is sized for the opening viewport.
            // Retain the requested window for subsequent gap recovery.
            var read = openingNavigation is not null && request.CompactTranscript
                ? request with { InitialTranscriptLimit = Math.Min(8, request.InitialTranscriptLimit) }
                : request;
            AgentChatSnapshotProjection snapshot;
            try
            {
                snapshot = await InvokeAsync(_owner.GetChatSnapshotAsync, read, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // A fast failure must also reach the first navigation. Starting
                // recovery here would observe changes in an unclaimed view.
                if (openingNavigation is not null)
                    await openingNavigation.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (_observationLock)
            {
                if (generation == _chatSnapshotLoadGeneration)
                {
                    _pendingChatSnapshotRequest = request;
                    _pendingChatSnapshot = snapshot;
                }
            }
            return snapshot;
        }
        catch (Exception exception)
        {
            var shouldResume = false;
            lock (_observationLock)
            {
                if (generation == _chatSnapshotLoadGeneration)
                {
                    _pendingChatSnapshotRequest = null;
                    _pendingChatSnapshot = null;
                    shouldResume = true;
                }
            }
            if (shouldResume
                && (hadActiveSnapshot
                    || IsRuntimeAvailabilityFailure(exception, cancellationToken)))
            {
                var startReason = ConnectionState switch
                {
                    AgentRuntimeConnectionState.Connected => ChangeObservationStartReason.HealthySnapshotHandoff,
                    AgentRuntimeConnectionState.Connecting => ChangeObservationStartReason.Initial,
                    _ => ChangeObservationStartReason.Recovery,
                };
                StartObservingChanges(startReason);
            }
            throw;
        }
    }

    public void CompleteChatSnapshot(AgentChatSnapshotProjection snapshot, bool applied)
    {
        var shouldResume = false;
        var authoritativeCachesInvalidated = false;
        lock (_observationLock)
        {
            if (!ReferenceEquals(_pendingChatSnapshot, snapshot))
            {
                return;
            }

            if (applied)
            {
                var runtimeChanged = HasRuntimeInstanceChanged(
                    _runtimeInstanceId,
                    snapshot.RuntimeInstanceId);
                AdoptRuntimeInstance(snapshot.RuntimeInstanceId);
                authoritativeCachesInvalidated = ApplyChatSnapshotCache(snapshot, runtimeChanged);
                // Preferred IDs are one-shot navigation hints. After a gap or
                // another client's selection, resolve the current owner state.
                _activeChatSnapshotRequest = snapshot.Preferences is not null && _pendingChatSnapshotRequest is { } request
                    ? new(request.InitialTranscriptLimit, CompactTranscript: request.CompactTranscript)
                    : _pendingChatSnapshotRequest;
            }
            _pendingChatSnapshotRequest = null;
            _pendingChatSnapshot = null;
            // A rejected initial History target has no published cursor.
            // An already active Chat still needs its previous subscription.
            shouldResume = applied || _activeChatSnapshotRequest is not null;
        }

        if (shouldResume)
        {
            StartObservingChanges(ChangeObservationStartReason.HealthySnapshotHandoff);
        }
        if (authoritativeCachesInvalidated)
        {
            RaiseAuthoritativeProjectionsChanged();
        }
    }

    private bool ApplyChatSnapshotCache(
        AgentChatSnapshotProjection snapshot,
        bool runtimeChanged)
    {
        lock (_cacheLock)
        {
            _activeSelection = new(snapshot.SelectedProfile?.ProfileId, snapshot.SelectedWorkspace?.WorkspaceId,
                snapshot.SelectedSession?.Session.SessionId);
            if (snapshot.Preferences is { } preferences) _selectionState?.Observe(preferences);
            var authoritativeCachesInvalidated = runtimeChanged || snapshot.Revision > _revision;
            if (authoritativeCachesInvalidated)
            {
                _dashboard = null;
                _dashboardLoad = null;
                _globalPermissions = null;
                _globalPermissionRevision = runtimeChanged
                    ? -1
                    : Math.Max(_globalPermissionRevision, snapshot.Revision);
                _globalPermissionGeneration++;
                _catalogSnapshot = null;
                _catalogGeneration++;
                _catalogs.Clear();
            }
            _workspaceSessions.Clear();
            _knownSessions.Clear();
            var retainedStreamingTurns = runtimeChanged
                ? Array.Empty<AgentTurnRecord>()
                : _knownTurns.Values
                    .Where(turn => turn.IsStreaming)
                    .ToArray();
            _knownTurns.Clear();
            foreach (var turn in retainedStreamingTurns)
            {
                CacheTurnCore(turn);
            }
            if (snapshot.SelectedWorkspace is not null)
            {
                var workspaceItems = snapshot.WorkspaceSessions.ToList();
                _workspaceSessions[snapshot.SelectedWorkspace.WorkspaceId] = workspaceItems;
                foreach (var item in workspaceItems)
                {
                    _knownSessions[item.Session.SessionId] = item;
                }
            }
            foreach (var turn in snapshot.InitialTranscript.Turns.Concat(
                         snapshot.InitialTranscript.Compact?.Entries.Select(entry => entry.Message).OfType<AgentTurnRecord>() ?? []))
            {
                CacheTurnCore(turn);
            }
            _revision = runtimeChanged
                ? snapshot.Revision
                : Math.Max(_revision, snapshot.Revision);
            return authoritativeCachesInvalidated;
        }
    }

    private static bool HasRuntimeInstanceChanged(
        string? current,
        string? incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(current))
        {
            return true;
        }
        return !string.Equals(current, incoming, StringComparison.Ordinal);
    }

    private void AdoptRuntimeInstance(string? runtimeInstanceId)
    {
        if (!string.IsNullOrWhiteSpace(runtimeInstanceId))
        {
            _runtimeInstanceId = runtimeInstanceId;
        }
    }
}
