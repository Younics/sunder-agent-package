using Sunder.Sdk.Packaging;
using Sunder.Sdk.Services;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.HistorySearch;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Runtime;

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentTransportProfileRequest(
    int RequestValueBytes,
    int ResponseValueBytes,
    int EventValueBytes,
    int ContentReferenceBytes,
    bool RuntimeReported);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentTransportProfile(
    int RequestValueBytes,
    int ResponseValueBytes,
    int EventValueBytes,
    int ContentReferenceBytes,
    bool RuntimeReported)
{
    internal static AgentTransportProfile StandardFallback { get; } = new(
        8 * 1024 * 1024,
        8 * 1024 * 1024,
        8 * 1024 * 1024,
        64 * 1024 * 1024,
        RuntimeReported: false);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChatSelection(
    [property: SunderValueConstraints(MaxLength = 4096)] string? ProfileId,
    [property: SunderValueConstraints(MaxLength = 4096)] string? WorkspaceId,
    Guid? SessionId);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChatPreferences(
    string RuntimeInstanceId,
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    AgentChatSelection Selection,
    bool SendOnEnter);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChatPreferencesRequest(
    [property: SunderValueConstraints(MaxLength = 4096)] string? WorkspaceId = null);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChatPreferencesUpdate(
    [property: SunderValueConstraints(MaxLength = 32)] string ExpectedRuntimeInstanceId,
    [property: SunderValueConstraints(Minimum = "0")] long ExpectedRevision,
    AgentChatSelection? Selection = null,
    bool? SendOnEnter = null);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChatSnapshotRequest(
    [property: SunderValueConstraints(Minimum = "1", Maximum = "500")] int InitialTranscriptLimit = 60,
    string? PreferredProfileId = null,
    string? PreferredWorkspaceId = null,
    Guid? PreferredSessionId = null,
    bool IncludeInitialTranscript = true,
    bool CompactTranscript = false,
    [property: SunderValueConstraints(Minimum = "1")] int? ResponseValueBytes = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChatPermissionProjection(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    AgentSessionPermissionState? SessionState,
    IReadOnlyList<AgentPendingPermissionRequestRecord> PendingRequests);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChatSnapshotProjection(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    IReadOnlyList<AgentProfileRecord> Profiles,
    IReadOnlyList<AgentWorkspaceRecord> Workspaces,
    IReadOnlyList<AgentWorkspaceBindingRecord> WorkspaceBindings,
    AgentProfileRecord? SelectedProfile,
    AgentWorkspaceRecord? SelectedWorkspace,
    AgentSessionSnapshot? SelectedSession,
    IReadOnlyList<AgentSessionSnapshot> WorkspaceSessions,
    AgentTranscriptPage InitialTranscript,
    AgentChatPermissionProjection Permissions,
    string? RuntimeInstanceId = null,
    AgentChatPreferences? Preferences = null);

internal interface IAgentChatSnapshotGateway
{
    event Action<AgentChatSnapshotProjection>? ChatSnapshotReloaded;

    Task<AgentChatSnapshotProjection> LoadChatSnapshotAsync(
        AgentChatSnapshotRequest request,
        CancellationToken cancellationToken = default);

    void CompleteChatSnapshot(AgentChatSnapshotProjection snapshot, bool applied);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentDashboardRequest;
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentDashboardProjection(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    IReadOnlyList<AgentProfileRecord> Profiles,
    IReadOnlyList<AgentWorkspaceRecord> Workspaces,
    IReadOnlyList<AgentWorkspaceBindingRecord> WorkspaceBindings);

internal interface IAgentDashboardLoader
{
    AgentChatSelectionStateService? Chat => null;
    event Action? DashboardInvalidated;

    Task<AgentDashboardProjection> LoadDashboardAsync(
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentSessionSnapshot(AgentSessionRecord Session, AgentRunCheckpointRecord? Checkpoint, AgentRunActivityUpdate? Activity = null,
    AgentSessionInputStatus? InputStatus = null, AgentPendingQuestion? PendingQuestion = null);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentPendingQuestion(Guid QuestionId, Guid SessionId, Guid RunId,
    [property: SunderValueConstraints(Minimum = "1")] long RunRevision,
    string Prompt, IReadOnlyList<string> Options);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal interface IAgentQuestionGateway
{
    AgentPendingQuestion? GetPendingQuestion(Guid sessionId);
    Task AnswerQuestionAsync(AgentPendingQuestion question, string answer, CancellationToken token);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentTranscriptPageDirection { Recent, Before, After, Turn }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentTranscriptPageRequest(
    Guid SessionId,
    AgentTranscriptPageDirection Direction,
    [property: SunderValueConstraints(Minimum = "1", Maximum = "500")] int Limit = 60,
    DateTimeOffset? AnchorCreatedAtUtc = null,
    Guid? AnchorTurnId = null,
    [property: SunderValueConstraints(Minimum = "1")] int? ResponseValueBytes = null);

// Keep presentation limits on the private owner contract. These queries
// are also used by the public runtime catalog or tool source.
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentOwnerCompactTranscriptRequest(
    AgentCompactTranscriptRequest Query,
    [property: SunderValueConstraints(Minimum = "1")] int? ResponseValueBytes = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentOwnerActivityMembersRequest(
    AgentTranscriptActivityMembersRequest Query,
    [property: SunderValueConstraints(Minimum = "1")] int? ResponseValueBytes = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentOwnerToolDetailRequest(
    AgentTranscriptToolDetailRequest Query,
    [property: SunderValueConstraints(Minimum = "1")] int? ResponseValueBytes = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentOwnerToolPresentationRequest(
    AgentToolPresentationRequest Query,
    [property: SunderValueConstraints(Minimum = "1")] int? ResponseValueBytes = null);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentTranscriptPage(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    IReadOnlyList<AgentTurnRecord> Turns,
    bool HasMore,
    TranscriptPageCursor? Continuation = null,
    AgentCompactTranscriptPage? Compact = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentTranscriptToolDetailResult(
    bool Found,
    AgentTranscriptToolDetailRecord? Detail);

internal interface IAgentTranscriptPageGateway
{
    Task<AgentTranscriptPage> LoadTranscriptPageAsync(
        AgentTranscriptPageRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Loads exact tool detail for lightweight transcript rows.</summary>
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public interface IAgentTranscriptToolDetailGateway
{
    /// <summary>Loads the detail matching the request's exact session and tool identity.</summary>
    Task<AgentTranscriptToolDetailRecord?> LoadToolDetailAsync(
        AgentTranscriptToolDetailRequest request,
        CancellationToken cancellationToken = default);
}

internal interface IAgentChatSessionCommandGateway
{
    Task<AgentSessionSnapshot> CreateRootSessionAsync(
        string title,
        string profileId,
        string? behaviorLoopId,
        string workspaceId,
        CancellationToken cancellationToken = default);

    Task<AgentSessionSnapshot> UpdateSessionAsync(
        AgentSessionRecord session,
        CancellationToken cancellationToken = default);

    Task DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

internal interface IAgentChatPermissionCommandGateway
{
    Task<AgentChatPermissionProjection> LoadSessionPermissionsAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal interface IAgentChatRunGateway
{
    Task<AgentRunCheckpointRecord?> ApprovePendingPermissionAsync(
        Guid sessionId,
        string requestId,
        bool approveForSession,
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal interface IAgentCorrelatedRunGateway
{
    Task<AgentRunCheckpointRecord> QueueUserMessageAsync(
        Guid sessionId,
        string profileId,
        string userMessage,
        string workspaceId,
        IReadOnlyList<AgentAttachmentUploadRequest> attachments,
        Guid userTurnId,
        CancellationToken cancellationToken = default);

    Task<AgentRunCheckpointRecord> RollbackAndQueueUserMessageAsync(
        Guid sessionId,
        Guid rollbackAnchorTurnId,
        string profileId,
        string userMessage,
        string workspaceId,
        IReadOnlyList<AgentAttachmentUploadRequest> attachments,
        Guid userTurnId,
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal interface IAgentRunCommandStatusGateway
{
    Task<AgentRunCommandStatus> GetRunCommandStatusAsync(
        Guid sessionId,
        Guid userTurnId,
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentCatalogRequest(
    AgentProfileRecord? Profile = null,
    string? ChatProviderId = null,
    string? EmbeddingProviderId = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentCatalogProjection(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    IReadOnlyList<AgentProviderDescriptor> ChatProviders,
    IReadOnlyList<AgentEmbeddingProviderDescriptor> EmbeddingProviders,
    IReadOnlyList<AgentBehaviorLoopDescriptor> BehaviorLoops,
    IReadOnlyList<AgentExecutionTargetDescriptor> ExecutionTargets,
    IReadOnlyList<AgentToolCatalogEntry> LocalTools,
    IReadOnlyList<AgentProfileSelectableCapabilityDescriptor> SelectableCapabilities,
    bool HasEmbeddingConsumers,
    IReadOnlyList<AgentModelDescriptor> ChatModels,
    IReadOnlyList<AgentEmbeddingModelDescriptor> EmbeddingModels,
    AgentProviderReadiness? ChatReadiness,
    AgentEmbeddingProviderReadiness? EmbeddingReadiness);

internal interface IAgentCatalogLoader
{
    Task<AgentCatalogProjection> LoadCatalogAsync(
        AgentCatalogRequest request,
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentProfileCommandKind { Create, Save, Delete }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentProfileCommand(
    AgentProfileCommandKind Kind,
    string? ProfileId = null,
    string? DisplayName = null,
    string? Description = null,
    string? Instructions = null,
    string? ChatProviderId = null,
    string? ChatModelId = null,
    string? EmbeddingProviderId = null,
    string? EmbeddingModelId = null,
    IReadOnlyList<AgentProfileSelectableCapabilityAssignmentRecord>? Assignments = null,
    string? BehaviorLoopId = null,
    string? BehaviorLoopSourceId = null,
    string? BehaviorLoopSettingsJson = null,
    string? ChatModelSettingsJson = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentProfileCommandResult(
    [property: SunderValueConstraints(Minimum = "0")] long Revision, AgentProfileRecord? Profile);

internal interface IAgentProfileCommandGateway
{
    Task SaveProfileAsync(
        string profileId,
        string displayName,
        string? description,
        string? instructions,
        string? chatProviderId,
        string? chatModelId,
        string? embeddingProviderId,
        string? embeddingModelId,
        IReadOnlyList<AgentProfileSelectableCapabilityAssignmentRecord>? selectableCapabilityAssignments = null,
        string? behaviorLoopId = null,
        string? behaviorLoopSourceId = null,
        string? behaviorLoopSettingsJson = null,
        string? chatModelSettingsJson = null,
        CancellationToken cancellationToken = default);

    Task DeleteProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentWorkspaceCommandKind { Create, Save, Delete, Warmup }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentWorkspaceCommand(
    AgentWorkspaceCommandKind Kind,
    string? WorkspaceId = null,
    string? DisplayName = null,
    string? Description = null,
    IReadOnlyList<AgentWorkspacePathRecord>? Paths = null,
    IReadOnlyList<AgentWorkspaceDocumentRecord>? Documents = null,
    string? ExecutionTargetId = null,
    string? SelectedProfileId = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentWorkspaceCommandResult(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    AgentWorkspaceRecord? Workspace,
    AgentExecutionTargetWarmupResult? Warmup = null);

internal interface IAgentWorkspaceCommandGateway
{
    Task<AgentWorkspaceRecord> CreateWorkspaceAsync(
        string displayName,
        CancellationToken cancellationToken = default);

    Task SaveWorkspaceAggregateAsync(
        string workspaceId,
        string displayName,
        string? description,
        IReadOnlyList<AgentWorkspacePathRecord> paths,
        IReadOnlyList<AgentWorkspaceDocumentRecord> documents,
        string? executionTargetId,
        CancellationToken cancellationToken = default);

    Task DeleteWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentSessionCommandKind { Create, Update, Delete }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentSessionCommand(
    AgentSessionCommandKind Kind,
    AgentSessionRecord? Session = null,
    string? Title = null,
    string? ProfileId = null,
    string? BehaviorLoopId = null,
    string? WorkspaceId = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentSessionCommandResult(
    [property: SunderValueConstraints(Minimum = "0")] long Revision, AgentSessionSnapshot? Session);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentRunCommandKind { Start, RollbackAndStart, Stop, ApprovePermission, DenyPermission, Queue, Steer, Replace, AnswerQuestion }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentInputMode { Queue, Steer }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentInputState { Pending, Delivered, Cancelled }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentPendingMessage(Guid UserTurnId, AgentInputMode Mode, string Text);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentSessionInputStatus(
    [property: SunderValueConstraints(Minimum = "0", Maximum = "32")] int PendingSteers,
    [property: SunderValueConstraints(Minimum = "0", Maximum = "32")] int QueuedTurns,
    AgentInputState LastState,
    IReadOnlyList<AgentPendingMessage>? PendingMessages = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentSessionInputGrant(string PackageId, bool AllowSteer);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentPackageAccess { Read, Queue, QueueAndSteer, Revoke }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentPackageAccessRequest(Guid SessionId, string WorkspaceId, string ProfileId,
    AgentPackageAccess Access, string? PackageId = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentPackageAccessSnapshot(Guid SessionId, string WorkspaceId, string ProfileId,
    IReadOnlyList<AgentSessionInputGrant> Grants);
internal interface IAgentPackageAccessGateway
{
    Task<AgentPackageAccessSnapshot> ManagePackageAccessAsync(AgentPackageAccessRequest request, CancellationToken cancellationToken);
}
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentInputReceipt(Guid RequestId, Guid SessionId, AgentInputMode Mode, AgentInputState State, Guid? RunId);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal interface IAgentBusyInputGateway
{
    Task SubmitBusyInputAsync(AgentRunCommand command, CancellationToken token);
    AgentSessionInputStatus? GetInputStatus(Guid sessionId);
}
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentRunCommand(
    AgentRunCommandKind Kind,
    Guid SessionId,
    string? ProfileId = null,
    string? UserMessage = null,
    string? WorkspaceId = null,
    IReadOnlyList<AgentAttachmentUploadHandle>? AttachmentHandles = null,
    Guid? RollbackAnchorTurnId = null,
    string? PermissionRequestId = null,
    bool ApproveForSession = false,
    Guid? UserTurnId = null,
    [property: SunderValueConstraints(Minimum = "0")] long? ExpectedRunRevision = null,
    Guid? QuestionId = null,
    [property: SunderValueConstraints(Minimum = "1")] int? ResponseValueBytes = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentRunCommandResult(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    AgentRunCheckpointRecord? Checkpoint,
    Guid? RunId = null,
    Guid? UserTurnId = null,
    AgentTurnRecord? UserTurn = null, AgentInputReceipt? Input = null, Guid? QuestionId = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentRunCommandStatusRequest(Guid SessionId, Guid UserTurnId);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentRunCommandStatus { Pending, Committed, Absent }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentRunCommandStatusResult(
    [property: SunderValueConstraints(Minimum = "0")] long Revision, AgentRunCommandStatus Status);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentPermissionCommandKind { Read, SetUnrestricted, SaveOverride, DeleteOverride }
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentPermissionCommand(
    AgentPermissionCommandKind Kind,
    Guid? SessionId = null,
    bool? IsEnabled = null,
    string? ActionId = null,
    string? BoundaryId = null,
    AgentPermissionDecision? Decision = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentPermissionProjection(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    AgentSessionPermissionState? SessionState,
    IReadOnlyList<AgentPermissionActionDescriptor> Actions,
    IReadOnlyList<AgentPermissionOverride> Overrides,
    IReadOnlyList<AgentPendingPermissionRequestRecord> PendingRequests);

internal interface IAgentGlobalPermissionGateway
{
    event Action? GlobalPermissionsInvalidated;

    Task SetDefaultUnrestrictedModeAsync(bool enabled, CancellationToken cancellationToken = default);

    Task<AgentPermissionProjection> LoadGlobalPermissionsAsync(
        CancellationToken cancellationToken = default);

    Task SaveOverrideAsync(
        string actionId,
        string boundaryId,
        AgentPermissionDecision decision,
        CancellationToken cancellationToken = default);

    Task DeleteOverrideAsync(
        string actionId,
        string boundaryId,
        CancellationToken cancellationToken = default);
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentUploadDescriptor(
    string FileName,
    string? MediaType,
    [property: SunderValueConstraints(Minimum = "1")] int SizeBytes,
    [property: SunderValueConstraints(MinLength = 64, MaxLength = 64)] string Sha256);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentUploadHandle(string TransferId);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentContentUploadRequest(
    AgentAttachmentUploadDescriptor Upload,
    SunderContent Content);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentContentUploadResult(AgentAttachmentUploadHandle Handle);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentContentDownloadRequest(AgentAttachmentMetadata Metadata);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentContentDownloadResult(SunderContent Content);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentContentDiscardRequest(AgentAttachmentUploadHandle Handle);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentAttachmentContentDiscardResult(bool Discarded);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentChangeSubscription(
    [property: SunderValueConstraints(Minimum = "0")] long AfterRevision = 0,
    bool SupportsTurnMutations = false,
    [property: SunderValueConstraints(Minimum = "1")] int? EventValueBytes = null);
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal enum AgentRuntimeChangeKind
{
    Connected = 0,
    ResnapshotRequired = 1,
    Profile = 2,
    Catalog = 3,
    Workspace = 4,
    Session = 5,
    Turn = 6,
    TranscriptReset = 7,
    RunActivity = 8,
    Permission = 9,
    TurnMutation = 10,
    ChatPreferences = 11,
}
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record AgentRuntimeChange(
    [property: SunderValueConstraints(Minimum = "0")] long Revision,
    AgentRuntimeChangeKind Kind,
    string? ProfileId = null,
    string? WorkspaceId = null,
    Guid? SessionId = null,
    AgentProfileRecord? Profile = null,
    AgentWorkspaceRecord? Workspace = null,
    AgentSessionSnapshot? Session = null,
    AgentTurnRecord? Turn = null,
    AgentTurnMutation? TurnMutation = null,
    AgentRunActivityUpdate? RunActivity = null,
    string? RuntimeInstanceId = null,
    AgentChatPreferences? Preferences = null);
