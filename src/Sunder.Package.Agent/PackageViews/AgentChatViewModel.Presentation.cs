using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentChatViewModel
{
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);

    public AgentChatViewModel(
        IAgentProfileGateway profileService,
        IAgentWorkspaceGateway workspaceService,
        IAgentSessionGateway sessionService,
        IAgentPermissionGateway permissionService,
        IAgentRunGateway runCoordinator,
        AgentChatSelectionStateService? selectionState = null,
        AgentToolPresentationService? toolPresentationService = null,
        TimeSpan? activityQuietDelay = null,
        IAgentExecutionGateway? warmupService = null,
        IPackageShellViewService? shellViewService = null,
        IAgentAttachmentGateway? attachmentService = null,
        IPackageSettingsNavigationService? settingsNavigationService = null)
        : this(
            profileService,
            workspaceService,
            sessionService,
            permissionService,
            runCoordinator,
            PresentationDispatcher.Capture(),
            selectionState,
            toolPresentationService,
            activityQuietDelay,
            warmupService,
            shellViewService,
            attachmentService,
            operationObserver: null,
            settingsNavigationService: settingsNavigationService)
    {
    }

    internal AgentChatViewModel(
        IAgentProfileGateway profileService,
        IAgentWorkspaceGateway workspaceService,
        IAgentSessionGateway sessionService,
        IAgentPermissionGateway permissionService,
        IAgentRunGateway runCoordinator,
        IPresentationDispatcher uiDispatcher,
        AgentChatSelectionStateService? selectionState = null,
        AgentToolPresentationService? toolPresentationService = null,
        TimeSpan? activityQuietDelay = null,
        IAgentExecutionGateway? warmupService = null,
        IPackageShellViewService? shellViewService = null,
        IAgentAttachmentGateway? attachmentService = null,
        PresentationOperationObserver? operationObserver = null,
        IPackageSettingsNavigationService? settingsNavigationService = null)
    {
        _activityTicker.SetEnabled(false);
        _lifetimeToken = _lifetimeCancellation.Token;
        _profileService = profileService;
        _workspaceService = workspaceService;
        _sessionService = sessionService;
        _turnMutationGateway = sessionService as IAgentTurnMutationGateway;
        _permissionService = permissionService;
        _attachmentService = attachmentService;
        _runCoordinator = runCoordinator;
        _correlatedRunCoordinator = runCoordinator as IAgentCorrelatedRunGateway;
        _runCommandStatusGateway = runCoordinator as IAgentRunCommandStatusGateway;
        _warmupService = warmupService;
        _selectionState = selectionState;
        _toolPresentationService = toolPresentationService ?? new AgentToolPresentationService();
        _shellViewService = shellViewService;
        _settingsNavigationService = settingsNavigationService;
        _uiDispatcher = uiDispatcher;
        _backgroundTasks = new PresentationTaskScope((exception, token) => _uiDispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                SetGlobalStatus(exception.Message);
            }
        }, token), _uiDispatcher.ShutdownToken);
        _operations = operationObserver
            ?? PresentationOperationObserver.CreateUnreported("Agent Chat");
        _permissionPanel = new AgentPermissionPanelState(permissionService, runCoordinator, uiDispatcher);
        _runtimeAvailability = profileService as IAgentRuntimeAvailability;
        _runtimeFailureClassifier = profileService as IAgentRuntimeFailureClassifier;
        _chatSnapshotGateway = profileService as IAgentChatSnapshotGateway;
        _transcriptPageGateway = sessionService as IAgentTranscriptPageGateway;
        _chatSessionCommandGateway = sessionService as IAgentChatSessionCommandGateway;
        _chatPermissionCommandGateway = permissionService as IAgentChatPermissionCommandGateway;
        if (_chatSnapshotGateway is not null)
        {
            _chatSnapshotGateway.ChatSnapshotReloaded += OnChatSnapshotReloaded;
        }
        if (_runtimeAvailability is not null)
        {
            _runtimeAvailability.ConnectionStateChanged += OnRuntimeConnectionStateChanged;
        }
        var rowFactory = new AgentTranscriptRowFactory(
            _toolPresentationService,
            LoadToolDetailAsync,
            _activityTicker,
            ResolveTurnSenderDisplayName,
            ResolveChildSessionLinksFromStore);
        var rowProjector = new TranscriptRowProjector<AgentTranscriptRowViewModel>(
            Messages,
            rowFactory,
            TranscriptVisibleRowLimit * 2);
        _timeline = new TranscriptTimelineState<AgentTranscriptRowViewModel>(
            rowProjector,
            InitialTranscriptTurnLimit,
            OlderTranscriptTurnPageSize,
            TranscriptVisibleRowLimit,
            uiDispatcher);
        if (sessionService is IAgentCompactTranscriptGateway compact)
        {
            _timeline.ConfigureCompact(compact.LoadCompactTranscriptAsync, compact.LoadActivityMembersAsync);
            _timeline.SetCompactMode(true);
            _timeline.CompactLoadFailed += ReportTranscriptPagingFailure;
        }
        RunActivityRow = new AgentActivityTranscriptRowViewModel(_activityTicker);
        TailSentinelRow = new AgentTranscriptTailSentinelRowViewModel();
        _transcriptItemsProjection = new TranscriptActivityProjection<AgentTranscriptRowViewModel>(
            Messages,
            static row => (row as AgentToolInvocationRowViewModel)?.ActivityMember,
            static (first, state) => new AgentActivityGroupRowViewModel(first, state),
            RunActivityRow,
            TailSentinelRow)
        {
            InitialNavigationAnchor = () => _timeline.SelectedAnchorKey,
            ProjectSuffix = ProjectTranscriptTail,
        };
        if (_timeline.SupportsCompact) _transcriptItemsProjection.SetPassThrough();
        TranscriptItems = _transcriptItemsProjection.Items;
        _runActivity = new AgentRunActivityState(
            () => IsDisplayedSessionRunActive,
            () => _timeline.IsFollowingLatest,
            activityQuietDelay,
            () => (_timeline.IsCompact, _timeline.HasCompactRunningTools));
        _timeline.RowsChanging += OnTimelineRowsChanging;
        _timeline.RowsChanged += OnTimelineRowsChanged;
        _timeline.PropertyChanged += OnTimelinePropertyChanged;
        _timeline.TurnProjected += OnTimelineTurnProjected;
        _runActivity.Changed += OnRunActivityStateChanged;
        PendingAttachments.CollectionChanged += OnPendingAttachmentsChanged;
        _profileService.ProfileChanged += OnProfilesChanged;
        _workspaceService.WorkspacesChanged += OnWorkspacesChanged;
        _sessionService.SessionChanged += OnSessionChanged;
        if (_turnMutationGateway is not null)
        {
            _turnMutationGateway.TurnMutated += OnTurnMutated;
        }
        else
        {
            _sessionService.TurnChanged += OnTurnChanged;
        }
        _sessionService.TranscriptReset += OnTranscriptReset;
        _sessionService.RunActivityChanged += OnRunActivityChanged;
    }

    private void RunOnUiThread(Action action)
    {
        _backgroundTasks.Run(_ => InvokeOnUiThreadAsync(action));
    }

    private async Task InvokeOnUiThreadAsync(Action action)
    {
        // Inline dispatch can reenter through a collection notification or run
        // concurrently on another thread. For queued dispatch, release the gate
        // as soon as the dispatcher accepts the work, before awaiting the UI.
        await _dispatchGate.WaitAsync().ConfigureAwait(false);
        Task work;
        try { work = _uiDispatcher.InvokeAsync(action); }
        finally { _dispatchGate.Release(); }
        await work.ConfigureAwait(false);
    }

    private void TrackBackgroundTask(Func<Task?> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        _backgroundTasks.Run(_ => operation() ?? Task.CompletedTask);
    }
}
