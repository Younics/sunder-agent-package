using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Models;

internal readonly record struct AgentDurableRunKey(
    Guid RunId,
    Guid SessionId,
    long RunRevision);

internal sealed record AgentDurableRunRecord(
    AgentDurableRunKey Key,
    long Epoch,
    AgentDurableRunStatus Status,
    string ProfileId,
    string UserMessage,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    AgentRunSuspension? Suspension = null,
    string? ContinuationToken = null,
    long ProviderCycleCount = 0,
    long ToolCallCount = 0,
    long SubmittedContextTokenCount = 0,
    Guid? UserTurnId = null,
    string? WorkspaceId = null,
    AgentRunAdmissionKind? AdmissionKind = null,
    Guid? RollbackAnchorTurnId = null,
    string? RequestFingerprint = null,
    DateTimeOffset? ExecutionStartedAtUtc = null)
{
    public AgentRunBudgetState BudgetState
        => new(ProviderCycleCount, ToolCallCount, SubmittedContextTokenCount);

    public AgentRunStatus PublicStatus => ToPublicStatus(Status);

    internal static AgentRunStatus ToPublicStatus(AgentDurableRunStatus status) => status switch
    {
        AgentDurableRunStatus.Preparing or AgentDurableRunStatus.PreparingInline or AgentDurableRunStatus.AwaitingParent => AgentRunStatus.Idle,
        AgentDurableRunStatus.WaitingForChildren or AgentDurableRunStatus.WaitingForAnswer or AgentDurableRunStatus.AnswerReady => AgentRunStatus.Running,
        _ => Enum.Parse<AgentRunStatus>(status.ToString()),
    };
}

internal sealed class AgentDurableRunLease(AgentDurableRunRecord run)
{
    private readonly Queue<Action> _notificationQueue = [];

    public AgentDurableRunKey Key { get; } = run.Key;

    public long Epoch { get; private set; } = run.Epoch;

    internal object SyncRoot { get; } = new();

    internal bool IsDispatchingNotifications { get; set; }

    internal Queue<Action> NotificationQueue => _notificationQueue;

    internal void AdvanceTo(long epoch)
    {
        if (epoch <= Epoch)
        {
            throw new InvalidOperationException("A durable run lease can only advance to a newer epoch.");
        }

        Epoch = epoch;
    }
}

internal sealed record AgentRunTransitionResult(
    AgentDurableRunRecord Run,
    AgentRunCheckpointRecord Checkpoint)
{
    public IReadOnlyList<AgentRunTransitionResult> EndedChildren { get; init; } = [];
    public IReadOnlyList<AgentCompletedStreamingTurn> CompletedStreamingTurns { get; init; } = [];

    public IReadOnlyList<AgentTurnRecord> ToolResultTurns { get; init; } = [];
    public AgentTurnRecord? FailedUserTurn { get; init; }
}

internal sealed record AgentRunStopPersistenceResult(
    AgentRunTransitionResult Transition,
    IReadOnlyList<AgentCompletedStreamingTurn> CompletedStreamingTurns);

internal readonly record struct AgentCompletedStreamingTurn(
    AgentTurnRecord Turn,
    int ContentLength);

internal sealed record AgentCheckpointPersistenceResult(
    AgentRunCheckpointRecord Checkpoint,
    IReadOnlyList<AgentCompletedStreamingTurn> CompletedStreamingTurns)
{
    public IReadOnlyList<AgentTurnRecord> ToolResultTurns { get; init; } = [];
}

internal sealed record AgentRunStartPersistenceResult(
    AgentRunTransitionResult Transition,
    AgentTurnRecord UserTurn,
    AgentTranscriptRollbackResult? Rollback);

internal enum AgentRunAdmissionKind
{
    Normal = 0,
    Rollback = 1,
}

internal sealed record AgentUserTurnAdmissionRequest(
    Guid UserTurnId,
    Guid SessionId,
    string ProfileId,
    string WorkspaceId,
    string UserMessage,
    AgentRunAdmissionKind AdmissionKind,
    Guid? RollbackAnchorTurnId,
    string RequestFingerprint,
    IReadOnlyList<AgentStoredAttachment> Attachments)
{
    internal bool IsCallerOwned { get; init; }
    internal string? CallerPackageId { get; init; }
    internal long? ReplacingRevision { get; init; }
    internal bool RequireIdleSession { get; init; }
}

internal sealed record AgentUserTurnAdmissionResult(
    AgentDurableRunRecord Run,
    AgentTurnRecord? UserTurn,
    AgentRunCheckpointRecord Checkpoint,
    AgentTranscriptRollbackResult? Rollback,
    bool IsExisting)
{
    public IReadOnlyList<AgentRunTransitionResult> EndedChildren { get; init; } = [];
    public IReadOnlyList<AgentCompletedStreamingTurn> CompletedStreamingTurns { get; init; } = [];

    public IReadOnlyList<AgentTurnRecord> ToolResultTurns { get; init; } = [];
}

internal sealed class AgentUserTurnConflictException(Guid userTurnId)
    : InvalidOperationException(
        $"User turn '{userTurnId}' was already admitted with a different request fingerprint.");

internal sealed class AgentRunTranscriptWriteRejectedException()
    : InvalidOperationException("The durable run changed before its transcript mutation could be committed.");

internal enum AgentDurableRunStatus
{
    Preparing = 0,
    Idle = 1,
    Running = 2,
    Interrupted = 3,
    Stopped = 4,
    Completed = 5,
    Failed = 6,
    WaitingForApproval = 7,
    AwaitingParent = 8,
    WaitingForChildren = 9,
    PreparingInline = 10,
    WaitingForAnswer = 11,
    AnswerReady = 12,
}
