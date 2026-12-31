using System.Diagnostics;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;
using Sunder.Sdk.Logging;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Runtime;

internal sealed partial class AgentAppRuntimeGateway
{
    private enum ChangeObservationStartReason
    {
        Initial,
        HealthySnapshotHandoff,
        Recovery,
    }

    public async Task StartObservationAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnavailable();
        StartObservingChanges();
        if (_selectionState is not { UsesOwner: true }) return;

        // The owner registers the subscriber before replay. A dashboard read
        // during replay can be invalidated by every earlier profile or workspace.
        try
        {
            await _initialReplay.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (_observationLock)
            {
                if (_initialReplay.TrySetResult() && _runtimeInstanceId is null)
                    _unobservedSnapshot = true;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnavailable();
    }

    public string? ObservedRuntimeFor(AgentChatSelectionStateService selection)
    {
        lock (_observationLock)
        {
            // A timeout in the middle of replay must read the current preferences,
            // even when an older event already supplied the correct instance ID.
            return !_disposed && _replayComplete && _observationCancellation is not null && IsRuntimeAvailable
                && selection is { UsesOwner: true } && ReferenceEquals(selection, _selectionState)
                ? _runtimeInstanceId : null;
        }
    }

    private void StartObservingChanges(
        ChangeObservationStartReason startReason = ChangeObservationStartReason.Initial)
    {
        lock (_observationLock)
        {
            if (_disposed || _observationCancellation is not null)
            {
                return;
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _observationCancellation = cancellation;
            _replayComplete = false;
            var generation = ++_observationGeneration;

            var token = cancellation.Token;
            var observation = Task.Run(() => ObserveChangesAsync(
                generation,
                startReason,
                token));
            lock (_producerTaskLock)
            {
                RetainProducerTaskCore(observation);
            }
        }
    }

    private void PauseObservingChanges()
    {
        CancellationTokenSource? cancellation;
        lock (_observationLock)
        {
            _observationGeneration++;
            cancellation = _observationCancellation;
            _observationCancellation = null;
        }

        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    private bool IsCurrentObservation(int generation)
    {
        lock (_observationLock)
        {
            return !_disposed
                   && _observationCancellation is not null
                   && generation == _observationGeneration;
        }
    }

    private async Task ObserveChangesAsync(
        int generation,
        ChangeObservationStartReason startReason,
        CancellationToken cancellationToken)
    {
        var reconnectDelay = InitialReconnectDelay;
        var nextSubscriptionReason = startReason;
        var resnapshotPending = false;
        while (!cancellationToken.IsCancellationRequested && IsCurrentObservation(generation))
        {
            var connectedAt = Stopwatch.GetTimestamp();
            var observedRuntimeIdentity = false;
            var opening = true;
            try
            {
                if (nextSubscriptionReason == ChangeObservationStartReason.Initial)
                {
                    SetConnectionStateIfCurrent(generation, AgentRuntimeConnectionState.Connecting);
                }
                else if (nextSubscriptionReason == ChangeObservationStartReason.Recovery)
                {
                    SetConnectionStateIfCurrent(generation, AgentRuntimeConnectionState.Reconnecting);
                }
                nextSubscriptionReason = ChangeObservationStartReason.Recovery;
                var subscription = await _resources.PrepareAsync(
                    new AgentChangeSubscription(_revision, SupportsTurnMutations: true), cancellationToken).ConfigureAwait(false);
                await foreach (var change in _owner.WatchChangesAsync(
                                   subscription,
                                   cancellationToken))
                {
                    opening = false;
                    if (!IsCurrentObservation(generation)) return;
                    observedRuntimeIdentity |= !string.IsNullOrWhiteSpace(change.RuntimeInstanceId);
                    if (resnapshotPending)
                    {
                        await ResnapshotAsync(generation, cancellationToken).ConfigureAwait(false);
                        resnapshotPending = false;
                    }
                    bool replayComplete;
                    lock (_observationLock)
                    {
                        if (!IsCurrentObservation(generation)) return;
                        // A reset instead of a replay has no trailing Connected marker.
                        // A contiguous reset can itself be part of a replay.
                        replayComplete = change.Kind == AgentRuntimeChangeKind.Connected
                            || change.Kind == AgentRuntimeChangeKind.ResnapshotRequired && change.Revision > _revision + 1;
                        // Check the timeout under the same lock as adopting the first
                        // Runtime identity, including an empty replay after replacement.
                        resnapshotPending = ApplyCurrentChange(change) || _unobservedSnapshot;
                        _unobservedSnapshot = false;
                    }
                    if (resnapshotPending)
                    {
                        await ResnapshotAsync(generation, cancellationToken).ConfigureAwait(false);
                        resnapshotPending = false;
                    }
                    SetConnectionStateIfCurrent(generation, AgentRuntimeConnectionState.Connected, replayComplete);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (SunderRpcException error) when (error.IsAppStopping) { return; }
            catch (InvalidOperationException error) when (opening && !cancellationToken.IsCancellationRequested
                && error.GetType() == typeof(InvalidOperationException) && _resources.IsTransportProfileRetired)
            {
                // During Runtime replacement, discovery can lose the connection before
                // an RPC response exists. Require SDK retirement of the previous owner
                // and negotiate a fresh binding before reopening this read-only watch.
            }
            catch (Exception exception) when (IsRuntimeAvailabilityFailure(exception, cancellationToken)
                || (!cancellationToken.IsCancellationRequested
                    && exception is SunderRpcException { Error.Kind: SunderRpcErrorKind.Cancelled or SunderRpcErrorKind.DeadlineExceeded }
                        or SunderRpcException { Error.Kind: SunderRpcErrorKind.ProviderFaulted, Error.Code: "rpc.provider.handler-fault" }
                        or SunderRpcException { Error.Kind: SunderRpcErrorKind.ResourceExhausted, Error.Code: "rpc.worker.stream-queue-limit" }))
            {
                // A lost Worker can fault the exact provider while streaming. An
                // Unavailable handler-fault from a live provider remains terminal.
                // Only resume this read-only watch, from the last applied revision.
            }
            catch (Exception exception)
            {
                long revision;
                lock (_observationLock)
                {
                    if (!IsCurrentObservation(generation)) return;
                    _observationCancellation!.Dispose();
                    _observationCancellation = null;
                    revision = _revision;
                    SetConnectionState(AgentRuntimeConnectionState.Unavailable);
                    if (_initialReplay.TrySetResult() && _runtimeInstanceId is null)
                        _unobservedSnapshot = true;
                }
                await _log.WarningAsync("agent.changes.stopped", "Live Agent updates stopped.",
                    new Dictionary<string, object?> { ["revision"] = revision,
                        ["reason"] = (exception as SunderRpcException)?.Error.Code ?? exception.GetType().Name }).ConfigureAwait(false);
                return;
            }
            if (!observedRuntimeIdentity && !HasKnownRuntimeInstance()) resnapshotPending = true;
            reconnectDelay = ResetReconnectDelayAfterStableConnection(connectedAt, reconnectDelay);
            SetConnectionStateIfCurrent(generation, AgentRuntimeConnectionState.Reconnecting);
            if (!await DelayForReconnectAsync(reconnectDelay, cancellationToken).ConfigureAwait(false)) return;
            reconnectDelay = NextReconnectDelay(reconnectDelay);
        }
    }

    private bool HasKnownRuntimeInstance()
    {
        lock (_observationLock)
        {
            return !string.IsNullOrWhiteSpace(_runtimeInstanceId);
        }
    }

    private static TimeSpan ResetReconnectDelayAfterStableConnection(
        long connectedAt,
        TimeSpan reconnectDelay)
        => Stopwatch.GetElapsedTime(connectedAt) >= TimeSpan.FromSeconds(30)
            ? InitialReconnectDelay
            : reconnectDelay;

    private bool ApplyCurrentChange(AgentRuntimeChange change)
    {
        if (!string.IsNullOrWhiteSpace(change.RuntimeInstanceId))
        {
            var runtimeChanged = !string.IsNullOrWhiteSpace(_runtimeInstanceId)
                                 && !string.Equals(
                                     _runtimeInstanceId,
                                     change.RuntimeInstanceId,
                                     StringComparison.Ordinal);
            _runtimeInstanceId = change.RuntimeInstanceId;
            if (runtimeChanged)
            {
                _revision = change.Revision;
                InvalidateAll();
                return true;
            }
        }
        if (change.Kind is AgentRuntimeChangeKind.ResnapshotRequired)
        {
            _revision = change.Revision;
            InvalidateAll();
            return true;
        }
        if (change.Kind is not AgentRuntimeChangeKind.Connected
            && change.Revision > _revision + 1)
        {
            _revision = change.Revision;
            InvalidateAll();
            return true;
        }
        if (change.Revision <= _revision && change.Kind is not AgentRuntimeChangeKind.Connected) return false;
        _revision = Math.Max(_revision, change.Revision);
        switch (change.Kind)
        {
            case AgentRuntimeChangeKind.ChatPreferences:
                if (change.Preferences is not { } preferences || preferences.RuntimeInstanceId != _runtimeInstanceId) return true;
                _selectionState?.Observe(preferences);
                return _activeSelection is not null && _activeSelection != preferences.Selection;
            case AgentRuntimeChangeKind.Connected:
                break;
            case AgentRuntimeChangeKind.Profile:
                InvalidateDashboard();
                Raise(ProfileChanged, change.ProfileId ?? string.Empty);
                break;
            case AgentRuntimeChangeKind.Catalog:
                InvalidateCatalog();
                Raise(SelectableCapabilitiesChanged);
                break;
            case AgentRuntimeChangeKind.Workspace:
                InvalidateDashboard();
                Raise(WorkspacesChanged);
                break;
            case AgentRuntimeChangeKind.Session:
                if (change.Session is { } session)
                {
                    CacheSession(session);
                }
                else if (change.SessionId is { } removedSessionId)
                {
                    RemoveCachedSession(removedSessionId);
                }
                if (change.SessionId is { } sessionId) Raise(SessionChanged, sessionId);
                break;
            case AgentRuntimeChangeKind.Turn:
                if (change.SessionId is { } turnSessionId && change.Turn is { } turn)
                {
                    CacheTurn(turn);
                    Raise(TurnChanged, turnSessionId, turn);
                    Raise(TurnMutated, new AgentTurnMutation(
                        turnSessionId,
                        turn.TurnId,
                        turn.ContentRevision,
                        AgentTurnMutationKind.Add,
                        BaseContentLength: 0,
                        Text: null,
                        turn.UpdatedAtUtc,
                        turn,
                        change.Revision));
                }
                break;
            case AgentRuntimeChangeKind.TurnMutation:
                if (change.TurnMutation is { } mutation)
                {
                    mutation = mutation with { RuntimeRevision = change.Revision };
                    var changedTurn = ApplyTurnMutationToCache(mutation);
                    Raise(TurnMutated, mutation);
                    if (changedTurn is not null)
                    {
                        Raise(TurnChanged, mutation.SessionId, changedTurn);
                    }
                }
                break;
            case AgentRuntimeChangeKind.TranscriptReset:
                if (change.SessionId is { } resetSessionId)
                {
                    RemoveCachedTurns(resetSessionId);
                    Raise(TranscriptReset, resetSessionId);
                }
                break;
            case AgentRuntimeChangeKind.RunActivity:
                if (change.SessionId is { } activitySessionId && change.RunActivity is { } activity)
                {
                    lock (_cacheLock)
                    {
                        if (!_knownSessions.TryGetValue(activitySessionId, out var current)
                            || current.Checkpoint?.RunRevision != activity.RunRevision
                            || current.Checkpoint.Status != AgentRunStatus.Running
                            || current.Activity is { } previous && previous.Sequence >= activity.Sequence)
                            break;
                        _knownSessions[activitySessionId] = current with { Activity = activity };
                    }
                    Raise(RunActivityChanged, activitySessionId, activity);
                }
                break;
            case AgentRuntimeChangeKind.Permission:
                if (InvalidateGlobalPermissions(change.Revision))
                {
                    Raise(GlobalPermissionsInvalidated);
                }
                if (change.SessionId is { } permissionSessionId)
                {
                    Raise(SessionChanged, permissionSessionId);
                }
                break;
        }
        return false;
    }

    private async Task ResnapshotAsync(int generation, CancellationToken cancellationToken)
    {
        await _resnapshotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsCurrentObservation(generation))
            {
                return;
            }

            InvalidateAll();
            AgentChatSnapshotRequest? chatRequest;
            lock (_observationLock)
            {
                chatRequest = _activeChatSnapshotRequest;
            }
            if (chatRequest is not null)
            {
                var snapshot = await InvokeAsync(
                    _owner.GetChatSnapshotAsync,
                    chatRequest,
                    cancellationToken).ConfigureAwait(false);
                if (!IsCurrentObservation(generation))
                {
                    return;
                }
                lock (_observationLock)
                {
                    var runtimeChanged = HasRuntimeInstanceChanged(
                        _runtimeInstanceId,
                        snapshot.RuntimeInstanceId);
                    if (!IsCurrentObservation(generation)
                        || (!runtimeChanged && snapshot.Revision < _revision))
                    {
                        return;
                    }
                    AdoptRuntimeInstance(snapshot.RuntimeInstanceId);
                    _ = ApplyChatSnapshotCache(snapshot, runtimeChanged);
                }
                Raise(ChatSnapshotReloaded, snapshot);
                RaiseAuthoritativeProjectionsChanged();
                return;
            }

            // Settings and History can be the only view in a presentation.
            if (_dashboardRequested)
                _ = await LoadDashboardAsync(cancellationToken).ConfigureAwait(false);
            if (_selectionState is { UsesOwner: true })
            {
                var preferences = await InvokeAsync(_owner.GetChatPreferencesAsync,
                    new AgentChatPreferencesRequest(), cancellationToken).ConfigureAwait(false);
                lock (_observationLock)
                {
                    if (!IsCurrentObservation(generation)) return;
                    if (_runtimeInstanceId is null || preferences.RuntimeInstanceId == _runtimeInstanceId)
                        _selectionState.Observe(preferences);
                }
            }
            if (!IsCurrentObservation(generation)) return;
            RaiseAuthoritativeProjectionsChanged();
        }
        finally
        {
            _resnapshotGate.Release();
        }
    }

    private void RaiseAuthoritativeProjectionsChanged()
    {
        Raise(DashboardInvalidated);
        Raise(GlobalPermissionsInvalidated);
    }
}
