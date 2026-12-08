using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.HistorySearch;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentChatViewModel : ObservableObject, IDisposable
{
    private const int InitialTranscriptTurnLimit = 45;
    private const int OlderTranscriptTurnPageSize = 30;
    private const int TranscriptVisibleRowLimit = 60;
    private const string SubsessionsViewId = "younics.ai.agent.subagents.sessions";
    private const string SubsessionNavigationSessionIdKey = "sessionId";
    private readonly IAgentProfileGateway _profileService;
    private readonly IAgentWorkspaceGateway _workspaceService;
    private readonly IAgentSessionGateway _sessionService;
    private readonly IAgentTurnMutationGateway? _turnMutationGateway;
    private readonly IAgentPermissionGateway _permissionService;
    private readonly IAgentAttachmentGateway? _attachmentService;
    private readonly IAgentRunGateway _runCoordinator;
    private readonly IAgentCorrelatedRunGateway? _correlatedRunCoordinator;
    private readonly IAgentRunCommandStatusGateway? _runCommandStatusGateway;
    private readonly IAgentExecutionGateway? _warmupService;
    private readonly AgentChatSelectionStateService? _selectionState;
    private readonly AgentToolPresentationService _toolPresentationService;
    private readonly IPackageShellViewService? _shellViewService;
    private readonly IPackageSettingsNavigationService? _settingsNavigationService;
    private readonly TranscriptTimelineState<AgentTranscriptRowViewModel> _timeline;
    private readonly TranscriptActivityProjection<AgentTranscriptRowViewModel> _transcriptItemsProjection;
    private readonly ActivityTicker _activityTicker = new();
    private readonly AgentRunActivityState _runActivity;
    private readonly AgentComposerState _composer = new();
    private readonly AgentPermissionPanelState _permissionPanel;
    private readonly IAgentRuntimeAvailability? _runtimeAvailability;
    private readonly IAgentRuntimeFailureClassifier? _runtimeFailureClassifier;
    private readonly IAgentChatSnapshotGateway? _chatSnapshotGateway;
    private readonly IAgentTranscriptPageGateway? _transcriptPageGateway;
    private IAgentTranscriptAnchorGateway? _transcriptAnchorGateway;
    private readonly IAgentChatSessionCommandGateway? _chatSessionCommandGateway;
    private readonly IAgentChatPermissionCommandGateway? _chatPermissionCommandGateway;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly AsyncOnce _initialization = new();
    private readonly PresentationTaskScope _backgroundTasks;
    private readonly SemaphoreSlim _selectionPersistenceGate = new(1, 1);
    private readonly SemaphoreSlim _composerReconciliationGate = new(1, 1);
    private readonly Dictionary<Guid, AgentSessionSnapshot> _snapshotSessions = [];
    private readonly Dictionary<Guid, string> _sessionDrafts = [];
    private readonly object _turnMutationQueueLock = new();
    private readonly Queue<Action> _transcriptWorkQueue = new();
    private List<AgentTurnMutation>? _openTurnMutationBatch;
    private bool _transcriptWorkDrainScheduled;
    private AgentSessionListItemViewModel? _observedSelectedSession;
    private readonly object _chatSnapshotRequestLock = new();
    private CancellationTokenSource? _chatSnapshotRequestCancellation;
    private CancellationTokenSource? _navigationHighlightCancellation;
    private long _navigationHighlightGeneration;
    private string _globalStatusText = string.Empty;
    private bool _isReconcilingSessionSelection;
    private bool _isRestoringReconciledSessionSelection;
    private bool _suppressWorkspaceSelection;
    private int _chatSnapshotRequestGeneration;
    private int _permissionRequestGeneration;
    private int _startupRecoveryPending;
    private int _startupRecoveryScheduled;
    private int _startupRecoveryConnectionGeneration;
    private int _startupRecoveryAttemptedConnectionGeneration;
    private long _appliedPermissionRevision;
    private string? _appliedRuntimeInstanceId;
    private bool _isApplyingChatSnapshot;
    private bool _isBatchingTranscriptNotifications;
    private bool _transcriptChangingRaisedInBatch;
    private bool _transcriptChangedInBatch;
    private bool _isInitialized;
    private bool _hasStartupError;
    private bool _disposed;

    internal void SetTranscriptAnchorGateway(IAgentTranscriptAnchorGateway gateway)
        => _transcriptAnchorGateway = gateway;

    private Task<AgentTranscriptToolDetailRecord?> LoadToolDetailAsync(
        AgentTranscriptToolDetailRequest request,
        CancellationToken cancellationToken)
        => _sessionService is IAgentTranscriptToolDetailGateway detailGateway
            ? detailGateway.LoadToolDetailAsync(request, cancellationToken)
            : Task.FromResult<AgentTranscriptToolDetailRecord?>(null);

    public ObservableCollection<AgentWorkspaceRecord> Workspaces { get; } = [];

    public ObservableCollection<AgentProfileRecord> Profiles { get; } = [];

    public ObservableCollection<AgentSessionListItemViewModel> Sessions { get; } = [];

    public ObservableCollection<AgentWorkspacePathChipViewModel> WideWorkspacePathChips { get; } = [];

    public ObservableCollection<AgentWorkspacePathChipViewModel> NarrowWorkspacePathChips { get; } = [];

    public ObservableCollection<AgentTranscriptRowViewModel> Messages { get; }
        = new TranscriptObservableCollection<AgentTranscriptRowViewModel>();

    public AgentActivityTranscriptRowViewModel RunActivityRow { get; }

    internal AgentTranscriptTailSentinelRowViewModel TailSentinelRow { get; }

    public ReadOnlyObservableCollection<AgentTranscriptRowViewModel> TranscriptItems { get; }

    public IReadOnlyList<string> WorkspacePathChipLabels => _workspacePathChipLabels;

    public ObservableCollection<AgentPendingPermissionRequestRecord> PendingPermissionRequests
        => _permissionPanel.Requests;

    public event Action? TranscriptChanged;

    public event Action<bool>? TranscriptChanging;

    public event Action<Guid>? TranscriptTailFollowRequested;

    internal bool IsInitialized => _isInitialized;

    internal Guid? DisplayedTranscriptSessionId => DisplayedSession?.SessionId;

    public bool IsSelectedSessionRunActive => SelectedSession?.IsRunActive == true;

    public bool IsSelectedSessionRunInactive =>
        SelectedSession is not null
        && !IsSelectedSessionRunActive
        && !HasPendingSessionInputs
        && !IsSendPending(SelectedSession.SessionId);

    public bool ShowSendAction =>
        !IsSelectedSessionSendPending() && (IsSelectedSessionRunInactive || IsRollbackPending);

    public bool ShowStopAction => (IsSelectedSessionRunActive || HasPendingSessionInputs) && !IsRollbackPending;

    private AgentSessionInputStatus? SelectedInputStatus => SelectedSession is { } session && _runCoordinator is IAgentBusyInputGateway busy
        ? busy.GetInputStatus(session.SessionId) : null;

    private bool HasPendingSessionInputs => SelectedInputStatus is { PendingSteers: > 0 } or { QueuedTurns: > 0 };

    public string? SessionInputStatus => SelectedInputStatus switch
    {
        { PendingSteers: > 0, QueuedTurns: > 0 } input => $"{input.PendingSteers} pending for this run · {input.QueuedTurns} queued for later",
        { PendingSteers: > 0 } input => $"{input.PendingSteers} pending for this run",
        { QueuedTurns: > 0 } input => $"{input.QueuedTurns} queued for later",
        { LastState: AgentInputState.Delivered } => "Last input delivered",
        { LastState: AgentInputState.Cancelled } => "Last input cancelled",
        _ => null,
    };

    public bool IsDisplayedSessionRunActive => DisplayedSession?.IsRunActive == true;

    public bool IsComposerCollapsed => !IsComposerExpanded;

    public bool CanUseChat =>
        SelectedSession is not null && SelectedProfile is not null && SelectedWorkspace is not null;

    public bool CannotUseChat => !CanUseChat;

    public bool HasWorkspaces => Workspaces.Count > 0;

    public bool HasNoWorkspaces => !HasWorkspaces;

    public bool HasWorkspacePathChips => _workspacePathChipLabels.Length > 0;

    public bool HasWideWorkspacePathOverflow => !string.IsNullOrWhiteSpace(WideWorkspacePathOverflowText);

    public bool HasNarrowWorkspacePathOverflow => !string.IsNullOrWhiteSpace(NarrowWorkspacePathOverflowText);

    public bool HasProfiles => Profiles.Count > 0;

    public bool HasNoProfiles => !HasProfiles;

    public bool HasSelectedSession => SelectedSession is not null;

    public bool ShowSetupInstructions => !CanUseChat;

    public bool ShowTranscriptSurface => IsComposerCollapsed || !CanUseChat;

    public bool ShowCollapsedComposer => CanUseChat && IsComposerCollapsed;

    public bool ShowExpandedComposer => CanUseChat && IsComposerExpanded;

    public bool IsRollbackPending => PendingRollbackTurnId is not null;

    public string ClearComposerButtonText => IsRollbackPending ? "Cancel Rollback" : "Clear";

    public string ClearComposerToolTipText => IsRollbackPending
        ? "Cancel rollback and clear message"
        : "Clear message and attachments";

    public bool CanLoadOlderTranscriptRows =>
        _timeline.CanLoadOlder && DisplayedSession is not null;

    public bool CanLoadNewerTranscriptRows =>
        _timeline.CanLoadNewer && DisplayedSession is not null;

    public bool HasOlderTranscriptRows => _timeline.HasOlderRows;

    public bool HasNewerTranscriptRows => _timeline.HasNewerRows;

    public bool IsLoadingOlderTranscriptRows => _timeline.IsLoadingOlder;

    public bool IsLoadingNewerTranscriptRows => _timeline.IsLoadingNewer;

    public bool IsTranscriptLoading => _timeline.IsInitialLoading;

    [ObservableProperty]
    private AgentWorkspaceRecord? _selectedWorkspace;

    [ObservableProperty]
    private AgentProfileRecord? _selectedProfile;

    [ObservableProperty]
    private AgentSessionListItemViewModel? _selectedSession;

    [ObservableProperty]
    private AgentSessionListItemViewModel? _displayedSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWideWorkspacePathOverflow))]
    private string _wideWorkspacePathOverflowText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNarrowWorkspacePathOverflow))]
    private string _narrowWorkspacePathOverflowText = string.Empty;

    public string DraftMessage
    {
        get => _composer.Text;
        set
        {
            if (string.Equals(_composer.Text, value, StringComparison.Ordinal))
            {
                return;
            }

            _composer.Text = value;
            if (SelectedSession is { } session && !string.Equals(session.DraftMessage, value, StringComparison.Ordinal))
                _draftRevisions[session.SessionId] = _draftRevisions.GetValueOrDefault(session.SessionId) + 1;
            OnPropertyChanged();
            OnDraftMessageChanged(value);
        }
    }

    public Guid? PendingRollbackTurnId
    {
        get => _composer.RollbackTurnId;
        set
        {
            if (_composer.RollbackTurnId == value)
            {
                return;
            }

            _composer.RollbackTurnId = value;
            OnPropertyChanged();
            OnPendingRollbackTurnIdChanged(value);
        }
    }

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _setupTitle = "Create a workspace before chatting";

    [ObservableProperty]
    private string _setupDescription =
        "Create an Agent, select a workspace and session, then start chatting.";

    [ObservableProperty]
    private bool _isSendOnEnterEnabled = true;

    [ObservableProperty]
    private bool _isComposerExpanded;

    partial void OnIsComposerExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsComposerCollapsed));
        OnPropertyChanged(nameof(ShowTranscriptSurface));
        OnPropertyChanged(nameof(ShowCollapsedComposer));
        OnPropertyChanged(nameof(ShowExpandedComposer));
    }

    private void OnDraftMessageChanged(string value)
    {
        if (
            SelectedSession is not null
            && !string.Equals(SelectedSession.DraftMessage, value, StringComparison.Ordinal)
        )
        {
            SelectedSession.DraftMessage = value;
        }

        if (SelectedSession is not null)
        {
            _sessionDrafts[SelectedSession.SessionId] = value;
        }

        SendMessageCommand.NotifyCanExecuteChanged();
        NotifyBusyInputCommandsChanged();
        ClearComposerCommand.NotifyCanExecuteChanged();
    }

    private void OnPendingRollbackTurnIdChanged(Guid? value)
    {
        OnPropertyChanged(nameof(IsRollbackPending));
        OnPropertyChanged(nameof(ClearComposerButtonText));
        OnPropertyChanged(nameof(ClearComposerToolTipText));
        OnPropertyChanged(nameof(ShowSendAction));
        OnPropertyChanged(nameof(ShowStopAction));
        SendMessageCommand.NotifyCanExecuteChanged();
        NotifyBusyInputCommandsChanged();
        ClearComposerCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanClearComposer))]
    private void ClearComposer()
    {
        if (IsRollbackPending)
        {
            CancelRollback();
            return;
        }

        DraftMessage = string.Empty;
        if (SelectedSession is not null)
        {
            SelectedSession.DraftMessage = string.Empty;
        }

        ClearPendingAttachments();
    }

    private bool CanClearComposer() =>
        IsRollbackPending || !string.IsNullOrEmpty(DraftMessage) || PendingAttachments.Count > 0;

    [RelayCommand(CanExecute = nameof(CanSendMessage), AllowConcurrentExecutions = true)]
    private Task SendMessageAsync()
        => _operations.SubmitAsync(
            SendMessageOperation,
            token => SendMessageCoreAsync(token),
            cancellationToken => ReconcileChatSnapshotAsync(cancellationToken));

    private bool CanQueueInput() => CanUseChat && _runCoordinator is IAgentBusyInputGateway && ShowStopAction
        && !IsSelectedSessionSendPending() && PendingAttachments.Count == 0 && !string.IsNullOrWhiteSpace(DraftMessage);

    private bool CanSendBusyInput() => IsSelectedSessionRunActive && CanQueueInput();

    private void NotifyBusyInputCommandsChanged()
    {
        SteerCommand.NotifyCanExecuteChanged();
        QueueCommand.NotifyCanExecuteChanged();
        ReplaceCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSendBusyInput))]
    private Task SteerAsync() => SubmitBusyAsync(AgentRunCommandKind.Steer);

    [RelayCommand(CanExecute = nameof(CanQueueInput))]
    private Task QueueAsync() => SubmitBusyAsync(AgentRunCommandKind.Queue);

    [RelayCommand(CanExecute = nameof(CanSendBusyInput))]
    private Task ReplaceAsync() => SubmitBusyAsync(AgentRunCommandKind.Replace);

    private Task SubmitBusyAsync(AgentRunCommandKind kind) => _operations.SubmitAsync(SendMessageOperation,
        token => SendMessageCoreAsync(token, kind), token => ReconcileChatSnapshotAsync(token));

    private async Task SendMessageCoreAsync(CancellationToken cancellationToken, AgentRunCommandKind? busyAction = null)
    {
        var selectedSession = SelectedSession;
        if (selectedSession is null)
        {
            SetGlobalStatus("Create or select a session first.");
            return;
        }

        var workspace = SelectedWorkspace;
        if (workspace is null)
        {
            ApplySessionStatus(
                selectedSession,
                "Select a workspace before chatting. Sessions are scoped to their workspace."
            );
            return;
        }

        var sessionId = selectedSession.SessionId;
        var targetRevision = selectedSession.DisplayedRunRevision;
        var workspaceId = workspace.WorkspaceId;
        var draftSnapshot = DraftMessage;
        var message = draftSnapshot;
        var pendingAttachments = PendingAttachments.ToArray();
        var attachments = pendingAttachments
            .Select(attachment => attachment.UploadRequest)
            .ToArray();
        var rollbackTurnId = _composer.RollbackTurnId;
        if (string.IsNullOrWhiteSpace(message) && attachments.Length == 0)
        {
            return;
        }

        var profile = SelectedProfile;
        if (profile is null)
        {
            ApplySessionStatus(selectedSession, "Select or create an Agent before chatting.");
            return;
        }

        var profileId = profile.ProfileId;

        // Reserve on the command's synchronous entry, before any RPC or history
        // read. Each submission has an exact identity; comparing old turns cannot
        // make admission safer and allowed queued commands to reuse a stale draft.
        var submission = _composer.TryBeginSubmission(
            sessionId,
            draftSnapshot,
            pendingAttachments,
            rollbackTurnId);
        if (submission is null)
        {
            return;
        }
        submission.DraftRevision = _draftRevisions.GetValueOrDefault(sessionId);
        NotifySendPendingStateChanged(sessionId);
        RequestTranscriptTailFollow(sessionId);

        var shouldEndSubmission = true;

        try
        {
            // Runtime performs authoritative provider validation after durable
            // admission. UI catalog discovery must not delay accepting a message.
            shouldEndSubmission = false;
            if (busyAction is { } action)
            {
                if (_runCoordinator is not IAgentBusyInputGateway busy || targetRevision is null
                    || pendingAttachments.Length != 0 || submission.RollbackTurnId is not null)
                    throw new InvalidOperationException("The session is no longer ready for busy input.");
                await busy.SubmitBusyInputAsync(new(action, sessionId, profileId, message, workspaceId,
                    UserTurnId: submission.UserTurnId, ExpectedRunRevision: targetRevision), cancellationToken).ConfigureAwait(false);
                await InvokeOnUiThreadAsync(() =>
                {
                    submission.Commit();
                    CompleteAuthoritativeComposerReconciliation(selectedSession, submission);
                    ApplySessionStatus(selectedSession, action switch
                    {
                        AgentRunCommandKind.Steer => "Steering message saved for the next model request.",
                        AgentRunCommandKind.Queue => "Message queued after this run.",
                        _ => "Replacement message accepted.",
                    });
                }).ConfigureAwait(false);
                shouldEndSubmission = true;
                return;
            }
            var coordinator = _correlatedRunCoordinator
                ?? throw new InvalidOperationException("Chat admission requires correlated user-turn identities.");
            if (submission.RollbackTurnId is { } anchorTurnId)
            {
                await coordinator.RollbackAndQueueUserMessageAsync(
                    sessionId,
                    anchorTurnId,
                    profileId,
                    message,
                    workspaceId,
                    attachments,
                    submission.UserTurnId,
                    cancellationToken
                ).ConfigureAwait(false);
            }
            else
            {
                await coordinator.QueueUserMessageAsync(
                    sessionId,
                    profileId,
                    message,
                    workspaceId,
                    attachments,
                    submission.UserTurnId,
                    cancellationToken
                ).ConfigureAwait(false);
            }

            shouldEndSubmission = await CompleteOrRestoreComposerSubmissionAsync(
                selectedSession,
                submission,
                restoreWhenMissing: false).ConfigureAwait(false);

            await InvokeOnUiThreadAsync(() =>
            {
                if (SelectedSession?.SessionId == sessionId)
                {
                    SyncSelectedSessionState(sessionId);
                }
                else
                {
                    UpdateSessionState(sessionId, markUnread: true);
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            shouldEndSubmission = await CompleteOrRestoreComposerSubmissionAsync(
                selectedSession,
                submission,
                restoreWhenMissing: _runCommandStatusGateway is null).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await InvokeOnUiThreadAsync(() =>
            {
                var isSubmissionComplete = submission.CompleteCommand();
                if (shouldEndSubmission || isSubmissionComplete)
                {
                    EndPendingSend(submission);
                }
                else
                {
                    ScheduleCompletedSubmissionReconciliation();
                }
            }).ConfigureAwait(false);
        }
    }

    private bool CanSendMessage() =>
        CanUseChat
        && !IsSelectedSessionSendPending()
        && (IsSelectedSessionRunInactive || IsRollbackPending)
        && (!string.IsNullOrWhiteSpace(DraftMessage) || PendingAttachments.Count > 0);

    [RelayCommand]
    private Task OpenSendSetupAsync(AgentTextTranscriptRowViewModel? row)
        => RunOperationAsync(OpenSendSetupOperation, token => OpenSendSetupCoreAsync(row, token),
            cancellationToken: _lifetimeCancellation.Token);

    private async Task OpenSendSetupCoreAsync(AgentTextTranscriptRowViewModel? row, CancellationToken token)
    {
        if (row?.SetupNotice is not { } notice) return;
        bool opened;
        if (notice.ProviderPackageId is { Length: > 0 } packageId)
            opened = _settingsNavigationService is not null
                && await _settingsNavigationService.OpenPackageSettingsAsync(packageId, cancellationToken: token);
        else if (notice.ProfileId is { Length: > 0 } profileId)
            opened = _shellViewService is not null
                && await _shellViewService.OpenViewPanelAsync(AgentProfilesView.ViewId,
                    new Dictionary<string, string?> { [AgentProfilesView.ProfileIdParameter] = profileId }, token);
        else return;
        if (!opened) await InvokeOnUiThreadAsync(() => SetGlobalStatus($"{row.SetupActionText} is unavailable in this host."));
    }

    [RelayCommand]
    private Task StopRunAsync(AgentSessionListItemViewModel? session)
    {
        var target = session ?? SelectedSession;
        return RunOperationAsync(
            StopRunOperation,
            cancellationToken => StopRunCoreAsync(target, cancellationToken),
            cancellationToken => ReconcileChatSnapshotAsync(cancellationToken));
    }

    private async Task StopRunCoreAsync(AgentSessionListItemViewModel? selectedSession, CancellationToken cancellationToken)
    {
        if (selectedSession is null)
        {
            return;
        }

        var sessionId = selectedSession.SessionId;
        var checkpoint = await _runCoordinator.StopAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        await InvokeOnUiThreadAsync(() =>
        {
            if (checkpoint is null)
            {
                ApplySessionStatus(selectedSession, "No active run to stop.");
                return;
            }

            if (SelectedSession?.SessionId == sessionId)
            {
                SyncSelectedSessionState(sessionId);
            }
            else
            {
                UpdateSessionState(sessionId, markUnread: true);
            }
        }).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _transcriptModeCancellation?.Cancel();
        _transcriptModeCancellation?.Dispose();
        _transcriptModeCancellation = null;
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Exchange(ref _startupRecoveryPending, 0);
        _lifetimeCancellation.Cancel();
        Interlocked.Increment(ref _navigationHighlightGeneration);
        _navigationHighlightCancellation?.Cancel();
        _navigationHighlightCancellation?.Dispose();
        _navigationHighlightCancellation = null;
        lock (_turnMutationQueueLock)
        {
            _openTurnMutationBatch = null;
            _transcriptWorkQueue.Clear();
            _transcriptWorkDrainScheduled = false;
        }
        lock (_chatSnapshotRequestLock)
        {
            _chatSnapshotRequestCancellation?.Cancel();
            _chatSnapshotRequestCancellation?.Dispose();
            _chatSnapshotRequestCancellation = null;
        }
        if (_chatSnapshotGateway is not null)
        {
            _chatSnapshotGateway.ChatSnapshotReloaded -= OnChatSnapshotReloaded;
        }
        if (_runtimeAvailability is not null)
        {
            _runtimeAvailability.ConnectionStateChanged -= OnRuntimeConnectionStateChanged;
        }
        if (_observedSelectedSession is not null)
        {
            _observedSelectedSession.PropertyChanged -= OnSelectedSessionPropertyChanged;
        }

        PendingAttachments.CollectionChanged -= OnPendingAttachmentsChanged;
        _profileService.ProfileChanged -= OnProfilesChanged;
        _workspaceService.WorkspacesChanged -= OnWorkspacesChanged;
        _sessionService.SessionChanged -= OnSessionChanged;
        if (_turnMutationGateway is not null)
        {
            _turnMutationGateway.TurnMutated -= OnTurnMutated;
        }
        else
        {
            _sessionService.TurnChanged -= OnTurnChanged;
        }
        _sessionService.TranscriptReset -= OnTranscriptReset;
        _sessionService.RunActivityChanged -= OnRunActivityChanged;
        _workspaceWarmupCts?.Cancel();
        _workspaceWarmupCts?.Dispose();
        _runActivity.Changed -= OnRunActivityStateChanged;
        _runActivity.Dispose();
        _transcriptItemsProjection.Dispose();
        RunActivityRow.Dispose();
        _timeline.PropertyChanged -= OnTimelinePropertyChanged;
        _timeline.TurnProjected -= OnTimelineTurnProjected;
        _timeline.Dispose();
        _activityTicker.Dispose();
        DisposeAttachmentPreviewImage();
        _operations.Dispose();
        _backgroundTasks.Dispose();
        _initialization.Dispose();
        _lifetimeCancellation.Dispose();
    }

    private void OnRuntimeConnectionStateChanged(AgentRuntimeConnectionState state)
    {
        RunOnUiThread(() =>
        {
            if (state is AgentRuntimeConnectionState.Unavailable or AgentRuntimeConnectionState.Reconnecting)
            {
                SetGlobalStatus(IAgentRuntimeAvailability.Notice(state));
            }
            else if (state == AgentRuntimeConnectionState.Connected)
            {
                if (_globalStatusText is IAgentRuntimeAvailability.ReconnectingMessage or IAgentRuntimeAvailability.StoppedMessage)
                {
                    _globalStatusText = string.Empty;
                }
                RefreshSetupState();
            }
        });

        if (state == AgentRuntimeConnectionState.Connected)
        {
            RequestStartupRecovery();
        }
    }

    internal void ReportPresentationFailure(Exception exception)
        => RunOnUiThread(() =>
        {
            if (!_disposed)
            {
                SetGlobalStatus(exception.Message);
            }
        });

}

public sealed record AgentWorkspacePathChipViewModel(string Label);
