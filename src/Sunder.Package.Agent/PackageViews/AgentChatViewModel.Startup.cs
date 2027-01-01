using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Shared.PackageViews;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentChatViewModel
{
    private Task _chatSnapshotOperation = Task.CompletedTask;
    private sealed record OpeningRead(TaskCompletionSource Navigation, Task Operation);
    private OpeningRead? _opening;

    // Called only for a newly selected, isolated Chat view. The owner resolves
    // the selection in the same read as the transcript. Do not publish rows or
    // persist a selection until the view has attached its placement handlers.
    internal void BeginOpeningRead()
    {
        if (_chatSnapshotGateway is null || _selectionState is not { UsesOwner: true }
            || _opening is not null || _disposed || _chatSnapshotRequestGeneration != 0
            || !_uiDispatcher.CheckAccess() || _uiDispatcher.ShutdownToken.IsCancellationRequested) return;
        var navigation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _opening = new(navigation, _initialization.RunAsync(token => InitializeCoreAsync(token, navigation.Task)));
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
        var initialization = _initialization.RunAsync(token => InitializeCoreAsync(token, null), cancellationToken);
        Volatile.Read(ref _opening)?.Navigation.TrySetResult();
        return initialization;
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken, Task? navigation)
    {
        if (_selectionState is { UsesOwner: false })
            await _selectionState.LoadPreferencesAsync(cancellationToken).ConfigureAwait(false);

        void ResetStartup()
        {
            _hasStartupError = false;
            _globalStatusText = string.Empty;
            if (_runtimeAvailability is { IsRuntimeAvailable: false })
            {
                SetGlobalStatus(IAgentRuntimeAvailability.Notice(_runtimeAvailability.ConnectionState));
            }
            RefreshSetupState();
        }

        // The constructor already runs on the dispatcher. Queuing this reset
        // behind XAML construction would also queue the first owner request.
        if (navigation is not null) ResetStartup();
        else await InvokeOnUiThreadAsync(ResetStartup).ConfigureAwait(false);

        var operation = BeginChatSnapshotRequest();
        await LoadAndApplyChatSnapshotAsync(
            new AgentChatSnapshotRequest(InitialTranscriptTurnLimit, CompactTranscript: _timeline.IsCompact),
            operation.Generation,
            operation.CancellationToken,
            navigation).ConfigureAwait(false);
    }

    internal void ReportStartupFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_runtimeFailureClassifier?.IsRetryableRuntimeFailure(exception) == true)
        {
            Interlocked.Exchange(ref _startupRecoveryPending, 1);
            RunOnUiThread(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _hasStartupError = false;
                SetGlobalStatus("Agent Runtime is unavailable. Reconnecting...");
                RefreshSetupState();
            });
            RequestStartupRecovery();
            return;
        }

        Interlocked.Exchange(ref _startupRecoveryPending, 0);
        RunOnUiThread(ApplyPermanentStartupFailure);
    }

    private void TryScheduleStartupRecovery()
    {
        var connectionGeneration = Volatile.Read(ref _startupRecoveryConnectionGeneration);
        if (_disposed
            || Volatile.Read(ref _startupRecoveryPending) == 0
            || _runtimeAvailability?.ConnectionState != AgentRuntimeConnectionState.Connected
            || connectionGeneration == Volatile.Read(ref _startupRecoveryAttemptedConnectionGeneration)
            || Interlocked.CompareExchange(ref _startupRecoveryScheduled, 1, 0) != 0)
        {
            return;
        }

        connectionGeneration = Volatile.Read(ref _startupRecoveryConnectionGeneration);
        Volatile.Write(ref _startupRecoveryAttemptedConnectionGeneration, connectionGeneration);
        _backgroundTasks.Run(RecoverStartupAsync);
    }

    private void RequestStartupRecovery()
    {
        if (_disposed
            || _runtimeAvailability?.ConnectionState != AgentRuntimeConnectionState.Connected)
        {
            return;
        }

        Interlocked.Increment(ref _startupRecoveryConnectionGeneration);
        TryScheduleStartupRecovery();
    }

    private async Task RecoverStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _startupRecoveryPending, 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (_runtimeFailureClassifier?.IsRetryableRuntimeFailure(
                    exception,
                    cancellationToken) == true)
            {
                Interlocked.Exchange(ref _startupRecoveryPending, 1);
                await InvokeOnUiThreadAsync(() =>
                {
                    if (!_disposed)
                    {
                        _hasStartupError = false;
                        SetGlobalStatus("Agent Runtime is unavailable. Reconnecting...");
                        RefreshSetupState();
                    }
                }).ConfigureAwait(false);
            }
            else
            {
                Interlocked.Exchange(ref _startupRecoveryPending, 0);
                await InvokeOnUiThreadAsync(ApplyPermanentStartupFailure).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _startupRecoveryScheduled, 0);
            TryScheduleStartupRecovery();
        }
    }

    private void ApplyPermanentStartupFailure()
    {
        if (_disposed)
        {
            return;
        }

        _hasStartupError = true;
        SetGlobalStatus("Unable to load Agent Chat. Navigate away and return to retry.");
        RefreshSetupState();
    }

    private void ScheduleChatSnapshotRequest(
        string? preferredProfileId,
        string? preferredWorkspaceId,
        Guid? preferredSessionId)
    {
        if (_disposed || !_isInitialized)
        {
            return;
        }

        var operation = BeginChatSnapshotRequest();
        var request = new AgentChatSnapshotRequest(
            InitialTranscriptTurnLimit,
            preferredProfileId,
            preferredWorkspaceId,
            preferredSessionId,
            CompactTranscript: _timeline.IsCompact);
        _chatSnapshotOperation = _backgroundTasks.Track(async _ =>
        {
            try
            {
                await LoadAndApplyChatSnapshotAsync(
                    request,
                    operation.Generation,
                    operation.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested)
            {
            }
        });
    }

    private (int Generation, CancellationToken CancellationToken) BeginChatSnapshotRequest()
    {
        CancellationTokenSource? previous;
        CancellationToken token;
        int generation;
        lock (_chatSnapshotRequestLock)
        {
            if (_disposed) return (_chatSnapshotRequestGeneration, new CancellationToken(true));
            previous = _chatSnapshotRequestCancellation;
            _chatSnapshotRequestCancellation = new CancellationTokenSource();
            token = _chatSnapshotRequestCancellation.Token;
            generation = ++_chatSnapshotRequestGeneration;
            // A History target can supersede the opening before it publishes.
            // An immediate return to Chat must not join that cancelled read.
            if (previous is not null && Interlocked.Exchange(ref _opening, null) is { } opening && !_isInitialized)
                _initialization.DetachPending(opening.Operation);
        }
        CancelSnapshotRequest(previous);
        return (generation, token);
    }

    // Only the caller that removed the source under the request lock may cancel
    // it. A callback can synchronously start another request or retire the view.
    private static void CancelSnapshotRequest(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        finally { source?.Dispose(); }
    }

    private bool IsCurrentChatSnapshotRequest(int generation)
    {
        lock (_chatSnapshotRequestLock)
        {
            return !_disposed && generation == _chatSnapshotRequestGeneration;
        }
    }

    private async Task LoadAndApplyChatSnapshotAsync(
        AgentChatSnapshotRequest request,
        int generation,
        CancellationToken cancellationToken,
        Task? navigation = null)
    {
        if (_chatSnapshotGateway is not null)
        {
            request = await ResolveAppSelectionAsync(request, cancellationToken).ConfigureAwait(false);
        }
        var snapshot = _chatSnapshotGateway is not null
            ? await _chatSnapshotGateway.LoadChatSnapshotAsync(request, cancellationToken, navigation).ConfigureAwait(false)
            : await LoadInProcessChatSnapshotAsync(request, cancellationToken).ConfigureAwait(false);
        var applied = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await InvokeOnUiThreadAsync(() =>
            {
                if (!IsCurrentChatSnapshotRequest(generation))
                {
                    return;
                }

                ApplyChatSnapshot(snapshot, forceTranscriptReplacement: false);
                applied = true;
            }).ConfigureAwait(false);
            if (applied)
            {
                await PersistAppliedSelectionAsync(
                    new(snapshot.SelectedProfile?.ProfileId, snapshot.SelectedWorkspace?.WorkspaceId,
                        snapshot.SelectedSession?.Session.SessionId),
                    snapshot.Preferences, generation, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _chatSnapshotGateway?.CompleteChatSnapshot(snapshot, applied);
        }
    }

    private async Task<AgentChatSnapshotRequest> ResolveAppSelectionAsync(
        AgentChatSnapshotRequest request,
        CancellationToken cancellationToken)
    {
        if (_selectionState is null or { UsesOwner: true })
        {
            return request;
        }

        var profileId = NormalizeSelection(request.PreferredProfileId)
                        ?? await _selectionState.GetSelectedProfileIdAsync(cancellationToken)
                            .ConfigureAwait(false);
        var workspaceId = NormalizeSelection(request.PreferredWorkspaceId)
                          ?? await _selectionState.GetSelectedWorkspaceIdAsync(cancellationToken)
                              .ConfigureAwait(false);
        var sessionId = request.PreferredSessionId;
        if (sessionId is null && workspaceId is not null)
        {
            sessionId = await _selectionState.GetSelectedSessionIdAsync(workspaceId, cancellationToken)
                .ConfigureAwait(false);
        }

        return request with
        {
            PreferredProfileId = profileId,
            PreferredWorkspaceId = workspaceId,
            PreferredSessionId = sessionId,
        };
    }

    internal async Task PersistAppliedSelectionAsync(
        AgentChatSelection selection,
        AgentChatPreferences? expected,
        int generation,
        CancellationToken cancellationToken)
    {
        if (_selectionState is null)
        {
            return;
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeToken);
        var operationCancellation = linkedCancellation.Token;
        await _selectionPersistenceGate.WaitAsync(operationCancellation).ConfigureAwait(false);
        try
        {
            operationCancellation.ThrowIfCancellationRequested();
            if (!IsCurrentChatSnapshotRequest(generation))
            {
                return;
            }

            if (_selectionState.UsesOwner && expected is null)
                throw new InvalidDataException("Missing owner preferences in the chat snapshot.");
            await _selectionState.SaveSelectionAsync(selection, _selectionState.UsesOwner ? expected : null,
                operationCancellation).ConfigureAwait(false);
        }
        finally
        {
            _selectionPersistenceGate.Release();
        }
    }

    private async Task<AgentChatSnapshotProjection> LoadInProcessChatSnapshotAsync(
        AgentChatSnapshotRequest request,
        CancellationToken cancellationToken)
    {
        await _workspaceService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var storedProfileIdTask = _selectionState is null
            ? Task.FromResult<string?>(null)
            : _selectionState.GetSelectedProfileIdAsync(cancellationToken);
        var storedWorkspaceIdTask = _selectionState is null
            ? Task.FromResult<string?>(null)
            : _selectionState.GetSelectedWorkspaceIdAsync(cancellationToken);
        await Task.WhenAll(storedProfileIdTask, storedWorkspaceIdTask).ConfigureAwait(false);
        var selectedProfileId = NormalizeSelection(request.PreferredProfileId)
                                ?? await storedProfileIdTask.ConfigureAwait(false);
        var selectedWorkspaceId = NormalizeSelection(request.PreferredWorkspaceId)
                                  ?? await storedWorkspaceIdTask.ConfigureAwait(false);
        var global = _profileService.ListProfiles();
        var workspaces = _workspaceService.ListWorkspaces();
        var selectedWorkspace = workspaces.FirstOrDefault(workspace => string.Equals(
                                    workspace.WorkspaceId,
                                    selectedWorkspaceId,
                                    StringComparison.OrdinalIgnoreCase))
                                ?? workspaces.FirstOrDefault();
        var profiles = selectedWorkspace is null ? global
            : _profileService.ListWorkspaceChatProfiles(selectedWorkspace.WorkspaceId, cancellationToken)
                .Concat(global).ToArray();
        var selectedProfile = profiles.FirstOrDefault(p => string.Equals(p.ProfileId, selectedProfileId,
            StringComparison.OrdinalIgnoreCase)) ?? global.FirstOrDefault() ?? profiles.FirstOrDefault();
        var storedSessionId = selectedWorkspace is null || _selectionState is null
            ? null
            : await _selectionState.GetSelectedSessionIdAsync(
                selectedWorkspace.WorkspaceId,
                cancellationToken).ConfigureAwait(false);
        var selectedSessionId = request.PreferredSessionId ?? storedSessionId;
        IReadOnlyList<AgentSessionRecord> sessionRecords = selectedWorkspace is null
            ? []
            : _sessionService.ListSessionsForWorkspace(selectedWorkspace.WorkspaceId);
        var rootSessions = sessionRecords.Where(static session => session.ParentSessionId is null).ToArray();
        var selectedSessionRecord = ResolveChatRootSession(sessionRecords, rootSessions, selectedSessionId);
        var sessionSnapshots = sessionRecords
            .Select(session => new AgentSessionSnapshot(
                session,
                _sessionService.GetLatestCheckpoint(session.SessionId),
                _sessionService.GetRunActivity(session.SessionId),
                PendingQuestion: (_runCoordinator as IAgentQuestionGateway)?.GetPendingQuestion(session.SessionId)))
            .ToArray();
        var selectedSession = selectedSessionRecord is null
            ? null
            : sessionSnapshots.First(item => item.Session.SessionId == selectedSessionRecord.SessionId);
        var limit = Math.Clamp(request.InitialTranscriptLimit, 1, 500);
        IReadOnlyList<AgentTurnRecord> turns = selectedSession is null
            || !request.IncludeInitialTranscript
            || request.CompactTranscript
            ? []
            : _sessionService is IAgentTranscriptHeaderGateway transcriptHeaders
                ? transcriptHeaders.ListRecentTranscriptHeaders(
                    selectedSession.Session.SessionId,
                    limit + 1)
                : _sessionService.ListRecentTurns(selectedSession.Session.SessionId, limit + 1)
                    .Select(TranscriptTurnTransportProjection.ProjectToolHeaders)
                    .ToArray();
        var hasMoreTurns = turns.Count > limit;
        if (hasMoreTurns)
        {
            turns = turns.Skip(turns.Count - limit).ToArray();
        }
        var compact = selectedSession is not null && request.IncludeInitialTranscript && request.CompactTranscript
                      && _sessionService is IAgentCompactTranscriptGateway compactGateway
            ? await compactGateway.LoadCompactTranscriptAsync(new(selectedSession.Session.SessionId,
                AgentCompactTranscriptDirection.Recent, limit), cancellationToken).ConfigureAwait(false)
            : null;

        var snapshot = new AgentChatSnapshotProjection(
            0,
            profiles,
            workspaces,
            workspaces.SelectMany(workspace => _workspaceService.ListBindings(workspace.WorkspaceId)).ToArray(),
            selectedProfile,
            selectedWorkspace,
            selectedSession,
            sessionSnapshots,
            new AgentTranscriptPage(
                0,
                turns,
                compact?.HasOlder ?? hasMoreTurns,
                turns.Count == 0 ? null : TranscriptPageCursor.FromTurn(turns[0]),
                compact),
            new AgentChatPermissionProjection(
                0,
                selectedSession is null
                    ? null
                    : _permissionService.GetSessionState(selectedSession.Session.SessionId),
                selectedSession is null
                    ? []
                    : _permissionService.ListPendingRequestsForSessionTree(selectedSession.Session.SessionId)));
        return snapshot;
    }

    private void ApplyChatSnapshot(
        AgentChatSnapshotProjection snapshot,
        bool forceTranscriptReplacement)
        => ApplyChatSnapshotCore(snapshot, forceTranscriptReplacement, applyTranscript: true);

    private void ApplyChatSnapshotCore(
        AgentChatSnapshotProjection snapshot,
        bool forceTranscriptReplacement,
        bool applyTranscript)
    {
        if (_disposed)
        {
            return;
        }

        if (_selectionState is { UsesOwner: true })
        {
            if (snapshot.Preferences is not { } preferences || preferences.RuntimeInstanceId != snapshot.RuntimeInstanceId)
                throw new InvalidDataException("Chat preferences do not belong to this Runtime.");
            _selectionState.Observe(preferences);
        }
        var wasInitialized = _isInitialized;
        var previousWorkspaceId = SelectedWorkspace?.WorkspaceId;
        var previousSessionId = SelectedSession?.SessionId;
        if (previousSessionId is { } capturedSessionId)
        {
            _sessionDrafts[capturedSessionId] = _composer.Text;
        }
        InstallSnapshotSessionCache(snapshot.WorkspaceSessions);
        var nextWorkspaceId = snapshot.SelectedWorkspace?.WorkspaceId;
        var nextSessionId = snapshot.SelectedSession?.Session.SessionId;
        var isSessionReplacement = previousSessionId != nextSessionId
                                   || !string.Equals(
                                       previousWorkspaceId,
                                       nextWorkspaceId,
                                       StringComparison.OrdinalIgnoreCase);
        _isApplyingChatSnapshot = true;
        _suppressWorkspaceSelection = true;
        try
        {
            if (_observedSelectedSession is not null)
            {
                _observedSelectedSession.PropertyChanged -= OnSelectedSessionPropertyChanged;
                _observedSelectedSession = null;
            }

            ReconcileProfiles(snapshot.Profiles);
            ReconcileWorkspaces(snapshot.Workspaces);
            SelectedProfile = snapshot.SelectedProfile is null
                ? null
                : Profiles.FirstOrDefault(profile => string.Equals(
                    profile.ProfileId,
                    snapshot.SelectedProfile.ProfileId,
                    StringComparison.OrdinalIgnoreCase));
            SelectedWorkspace = snapshot.SelectedWorkspace is null
                ? null
                : Workspaces.FirstOrDefault(workspace => string.Equals(
                    workspace.WorkspaceId,
                    snapshot.SelectedWorkspace.WorkspaceId,
                    StringComparison.OrdinalIgnoreCase));

            ReconcileSessionSnapshots(snapshot.WorkspaceSessions);
            SelectedSession = snapshot.SelectedSession is null
                ? null
                : Sessions.FirstOrDefault(session =>
                    session.SessionId == snapshot.SelectedSession.Session.SessionId);
            DisplayedSession = SelectedSession;
            if (isSessionReplacement)
            {
                _permissionReload = null;
                ClearRollbackStateOnly();
                ClearPendingAttachments();
                IsComposerDropTargetActive = false;
                CloseAttachmentPreview();
            }
            if (SelectedSession is not null)
            {
                SelectedSession.IsSelected = true;
                SelectedSession.ClearUnreadActivity();
                _observedSelectedSession = SelectedSession;
                _observedSelectedSession.PropertyChanged += OnSelectedSessionPropertyChanged;
                if (_sessionDrafts.TryGetValue(SelectedSession.SessionId, out var draft))
                {
                    SelectedSession.DraftMessage = draft;
                }
                _composer.Text = SelectedSession.DraftMessage;
            }
            else
            {
                _composer.Text = string.Empty;
            }

            var runtimeInstanceChanged = !string.Equals(
                snapshot.RuntimeInstanceId,
                _appliedRuntimeInstanceId,
                StringComparison.Ordinal);
            if (runtimeInstanceChanged)
            {
                ResetPermissionRuntime(snapshot.RuntimeInstanceId);
            }
            if (runtimeInstanceChanged
                || isSessionReplacement
                || snapshot.Permissions.Revision >= _appliedPermissionRevision)
            {
                _appliedPermissionRevision = snapshot.Permissions.Revision;
                _permissionPanel.ApplySnapshot(
                    SelectedSession?.SessionId,
                    snapshot.Permissions.SessionState,
                    snapshot.Permissions.PendingRequests);
            }
            if (applyTranscript)
            {
                ApplySnapshotTranscript(snapshot, forceTranscriptReplacement || !wasInitialized);
            }
        }
        finally
        {
            _suppressWorkspaceSelection = false;
            _isApplyingChatSnapshot = false;
        }

        _isInitialized = true;
        ScheduleCompletedSubmissionReconciliation();
        OnPropertyChanged(nameof(SupportsAttachments));
        OnPropertyChanged(nameof(DraftMessage));
        NotifyProfileStateChanged();
        NotifyWorkspaceStateChanged();
        RefreshWorkspacePathChips();
        NotifyPermissionPanelChanged();
        NotifySelectedSessionRunStateChanged();
        NotifyDisplayedSessionStateChanged();
        CreateSessionCommand.NotifyCanExecuteChanged();
        RefreshSetupState();
        if (DisplayedSession is not null)
        {
            StatusText = DisplayedSession.StatusText;
        }
        if (!string.Equals(
                previousWorkspaceId,
                SelectedWorkspace?.WorkspaceId,
                StringComparison.OrdinalIgnoreCase))
        {
            ScheduleSelectedWorkspaceWarmup();
        }
    }

    private void InstallSnapshotSessionCache(IReadOnlyList<AgentSessionSnapshot> sessions)
    {
        _snapshotSessions.Clear();
        foreach (var session in sessions)
        {
            _snapshotSessions[session.Session.SessionId] = session;
        }
    }

    private void ApplySnapshotTranscript(
        AgentChatSnapshotProjection snapshot,
        bool forceReplacement)
    {
        if (DisplayedSession is null)
        {
            if (_timeline.SessionId is not null)
            {
                _timeline.ClearSession();
            }
            return;
        }

        if (_timeline.IsCompact)
        {
            if (snapshot.InitialTranscript.Compact is not { } compact) { RefreshTranscript(forceReplacement); return; }
            if (!forceReplacement && _timeline.SessionId == DisplayedSession.SessionId)
            {
                _timeline.ReconcileCompactSnapshot(compact);
                return;
            }
            var compactTicket = _timeline.BeginInitialLoad(DisplayedSession.SessionId, forceReplacement);
            if (_timeline.TryCompleteCompactInitialLoad(compactTicket, compact))
            {
                TrackCheckpointActivity(snapshot.SelectedSession?.Checkpoint);
                ApplyRunActivityState();
            }
            return;
        }

        var isSessionReplacement = _timeline.SessionId != DisplayedSession.SessionId;
        var replacedTranscript = forceReplacement || isSessionReplacement;
        if (replacedTranscript)
        {
            var previousRunActivityTurns = isSessionReplacement
                ? null
                : SelectRunActivityTurns(_timeline.Projector.TurnWindow.OrderedTurns());
            if (isSessionReplacement)
            {
                _runActivity.Reset();
            }
            var ticket = _timeline.BeginInitialLoad(
                DisplayedSession.SessionId,
                forceReplacement);
            var applied = _timeline.TryCompleteInitialLoad(
                ticket,
                snapshot.InitialTranscript.Turns,
                snapshot.InitialTranscript.HasMore,
                snapshot.InitialTranscript.Continuation);
            if (applied && previousRunActivityTurns is not null)
            {
                ReconcileRunActivityAfterAuthoritativeReplacement(previousRunActivityTurns);
            }
            if (applied)
            {
                _runActivity.RebuildActiveToolCalls(
                    SelectRunActivityTurns(_timeline.Projector.TurnWindow.OrderedTurns()));
            }
        }
        else
        {
            var currentTurns = _timeline.Projector.TurnWindow.OrderedTurns()
                .ToDictionary(turn => turn.TurnId);
            foreach (var turn in snapshot.InitialTranscript.Turns)
            {
                if (!currentTurns.TryGetValue(turn.TurnId, out var current)
                    || current.ContentRevision != turn.ContentRevision
                    || current.UpdatedAtUtc != turn.UpdatedAtUtc)
                {
                    _timeline.ApplyLiveTurn(turn);
                }
            }
        }

        if (replacedTranscript)
        {
            TrackCheckpointActivity(snapshot.SelectedSession?.Checkpoint);
            ApplyRunActivityState();
        }
        StatusText = DisplayedSession.StatusText;
    }

    private void ReconcileRunActivityAfterAuthoritativeReplacement(
        IReadOnlyList<AgentTurnRecord> previousTurns)
    {
        var currentTurns = SelectRunActivityTurns(_timeline.Projector.TurnWindow.OrderedTurns());
        if (HaveSameRunActivityTurns(previousTurns, currentTurns))
        {
            return;
        }

        _runActivity.Reset();
        foreach (var turn in currentTurns)
        {
            _runActivity.TrackTurn(turn, scheduleQuietTimer: true);
        }
    }

    private static AgentTurnRecord[] SelectRunActivityTurns(IEnumerable<AgentTurnRecord> turns)
    {
        var orderedTurns = turns.ToArray();
        var latestUserIndex = Array.FindLastIndex(
            orderedTurns,
            turn => turn.Role == AgentMessageRole.User);
        return latestUserIndex < 0 ? orderedTurns : orderedTurns[latestUserIndex..];
    }

    private static bool HaveSameRunActivityTurns(
        IReadOnlyList<AgentTurnRecord> first,
        IReadOnlyList<AgentTurnRecord> second)
        => first.Count == second.Count
           && first.Zip(second).All(pair =>
               pair.First.TurnId == pair.Second.TurnId
               && pair.First.Role == pair.Second.Role
               && pair.First.Kind == pair.Second.Kind
               && pair.First.Items.SequenceEqual(pair.Second.Items));

    private void ReconcileProfiles(IReadOnlyList<AgentProfileRecord> profiles)
    {
        var desiredIds = profiles.Select(profile => profile.ProfileId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = Profiles.Count - 1; index >= 0; index--)
        {
            if (!desiredIds.Contains(Profiles[index].ProfileId))
            {
                Profiles.RemoveAt(index);
            }
        }
        for (var index = 0; index < profiles.Count; index++)
        {
            var profile = profiles[index];
            var existingIndex = -1;
            for (var candidate = 0; candidate < Profiles.Count; candidate++)
            {
                if (string.Equals(
                        Profiles[candidate].ProfileId,
                        profile.ProfileId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = candidate;
                    break;
                }
            }
            if (existingIndex < 0)
            {
                Profiles.Insert(index, profile);
            }
            else
            {
                if (!Equals(Profiles[existingIndex], profile))
                {
                    Profiles[existingIndex] = profile;
                }
                if (existingIndex != index)
                {
                    Profiles.Move(existingIndex, index);
                }
            }
        }
    }

    private void OnChatSnapshotReloaded(AgentChatSnapshotProjection snapshot)
    {
        if (_disposed)
        {
            return;
        }

        var operation = BeginChatSnapshotRequest();
        EnqueueTranscriptBoundary(() =>
        {
            if (IsCurrentChatSnapshotRequest(operation.Generation))
            {
                ApplyChatSnapshot(snapshot, forceTranscriptReplacement: true);
            }
        });
    }

    private static AgentSessionRecord? ResolveChatRootSession(
        IReadOnlyList<AgentSessionRecord> workspaceSessions,
        IReadOnlyList<AgentSessionRecord> rootSessions,
        Guid? selectedSessionId)
    {
        var selected = selectedSessionId is null
            ? null
            : workspaceSessions.FirstOrDefault(session => session.SessionId == selectedSessionId.Value);
        if (selected?.ParentSessionId is not null)
        {
            var rootSessionId = selected.RootSessionId ?? selected.ParentSessionId.Value;
            selected = rootSessions.FirstOrDefault(session => session.SessionId == rootSessionId);
        }

        return selected is { ParentSessionId: null }
            ? selected
            : rootSessions.FirstOrDefault();
    }

    private static string? NormalizeSelection(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
