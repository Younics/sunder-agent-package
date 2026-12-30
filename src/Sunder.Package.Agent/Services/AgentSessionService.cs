using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.Runtime;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentSessionService(AgentLocalStore store, IServiceProviders<AgentServices.ISessionCleanerService>? cleaners = null)
    : IAgentSessionGateway,
      IAgentTurnMutationGateway,
      IAgentTranscriptHeaderGateway,
      IAgentTranscriptToolDetailGateway
{
    private readonly AgentLocalStore _store = store;
    private readonly IServiceProviders<AgentServices.ISessionCleanerService>? _cleaners = cleaners;

    internal AgentLocalStore Store => _store;
    internal AgentPreparedTools PreparedTools { get; } = new();

    internal AgentMemoryConsistencyBarrier? GetMemoryConsistencyBarrier(Guid runId)
        => _store.GetMemoryConsistencyBarrier(runId);

    public event Action<Guid>? SessionChanged;

    public event Action<Guid, AgentTurnRecord>? TurnChanged;

    public event Action<AgentTurnMutation>? TurnMutated;

    public event Action<Guid>? TranscriptReset;

    public event Action<Guid, AgentRunActivityUpdate>? RunActivityChanged;

    public AgentSessionRecord CreateSession(
        string title,
        Guid? parentSessionId = null,
        Guid? rootSessionId = null,
        Guid? parentRunId = null,
        long? parentRunRevision = null,
        string? parentToolCallId = null,
        string? taskId = null,
        string? profileId = null,
        string? behaviorLoopId = null,
        string? agentKind = null,
        string? workspaceId = null)
    {
        workspaceId = ResolveWorkspaceId(parentSessionId, workspaceId);
        if (!WorkspaceProfileId.Allows(profileId, workspaceId)
            || WorkspaceProfileId.IsChild(profileId) && parentSessionId is null
            || WorkspaceProfileId.IsBound(profileId) && _store.GetProfile(profileId!) is null)
            throw new AgentSessionOperationException("Select an enabled agent for this workspace.");
        var session = _store.CreateSession(title, parentSessionId, rootSessionId, parentRunId, parentRunRevision, parentToolCallId, taskId, profileId, behaviorLoopId, agentKind, workspaceId);
        NotifySessionChanged(session.SessionId);
        return session;
    }

    public void UpdateSession(AgentSessionRecord session)
    {
        session = NormalizeSessionWorkspaceForUpdate(session);
        if (!WorkspaceProfileId.Allows(session.ProfileId, session.WorkspaceId))
            throw new AgentSessionOperationException("The agent belongs to a different workspace.");
        _store.UpdateSession(session);
        NotifySessionChanged(session.SessionId);
    }

    public async Task DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var cleaners = await SnapshotSessionDataCleanersAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var deletedSessionIds = DeleteSessionRecords(sessionId, cleaners);
        await CompleteSessionDeletionAsync(deletedSessionIds).ConfigureAwait(false);
    }

    internal IReadOnlyList<Guid> DeleteSessionRecords(Guid sessionId, IReadOnlyList<AgentSessionDataCleanerIdentity> cleaners)
        => _store.DeleteSessionTree(sessionId, cleaners);

    internal async Task CompleteSessionDeletionAsync(IReadOnlyList<Guid> deletedSessionIds)
    {
        await PreparedTools.ReleaseSuspensionsAsync(item => deletedSessionIds.Contains(item.Run.SessionId)).ConfigureAwait(false);
        foreach (var deletedSessionId in deletedSessionIds)
        {
            NotifySessionChanged(deletedSessionId);
        }
        await DispatchPendingSessionCleanupAsync().ConfigureAwait(false);
    }

    private string ResolveWorkspaceId(Guid? parentSessionId, string? workspaceId)
    {
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId);
        if (parentSessionId is not null)
        {
            var parentWorkspaceId = NormalizeWorkspaceId(_store.GetSession(parentSessionId.Value)?.WorkspaceId);
            if (parentWorkspaceId is null)
            {
                throw new AgentSessionOperationException("Child sessions must have a parent session with an assigned workspace.");
            }

            if (normalizedWorkspaceId is not null
                && !string.Equals(normalizedWorkspaceId, parentWorkspaceId, StringComparison.OrdinalIgnoreCase))
            {
                throw new AgentSessionOperationException("Child sessions must use their parent session workspace.");
            }

            return parentWorkspaceId;
        }

        if (normalizedWorkspaceId is null)
        {
            throw new AgentSessionOperationException("Root sessions must be created with an explicit workspace id.");
        }

        if (IsUnassignedSessionsWorkspace(normalizedWorkspaceId))
        {
            throw new AgentSessionOperationException("Root sessions cannot be created in Unassigned Sessions.");
        }

        return normalizedWorkspaceId;
    }

    private AgentSessionRecord NormalizeSessionWorkspaceForUpdate(AgentSessionRecord session)
    {
        var workspaceId = NormalizeWorkspaceId(session.WorkspaceId)
            ?? throw new AgentSessionOperationException("Sessions must have an assigned workspace.");
        var current = _store.GetSession(session.SessionId)
            ?? throw new AgentSessionOperationException("Session was not found.");
        var currentWorkspaceId = NormalizeWorkspaceId(current.WorkspaceId);
        if (currentWorkspaceId is null)
        {
            return session with { WorkspaceId = workspaceId };
        }

        if (IsUnassignedSessionsWorkspace(workspaceId) && !IsUnassignedSessionsWorkspace(currentWorkspaceId))
        {
            throw new AgentSessionOperationException("Sessions cannot be moved to Unassigned Sessions.");
        }

        if (!IsUnassignedSessionsWorkspace(workspaceId)
            && !IsUnassignedSessionsWorkspace(currentWorkspaceId)
            && !string.Equals(workspaceId, currentWorkspaceId, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentSessionOperationException("Sessions cannot be moved between workspaces.");
        }

        if (!IsUnassignedSessionsWorkspace(workspaceId)
            && IsUnassignedSessionsWorkspace(currentWorkspaceId)
            && current.ParentSessionId is null)
        {
            throw new AgentSessionOperationException("Unassigned root sessions cannot be moved into a workspace.");
        }

        return session with { WorkspaceId = workspaceId };
    }

    private static string? NormalizeWorkspaceId(string? workspaceId)
        => string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();

    private static bool IsUnassignedSessionsWorkspace(string workspaceId)
        => string.Equals(workspaceId, AgentLocalStore.UnassignedSessionsWorkspaceId, StringComparison.OrdinalIgnoreCase);

    internal Task<IReadOnlyList<AgentSessionDataCleanerIdentity>> SnapshotSessionDataCleanersAsync(CancellationToken cancellationToken = default)
        => SnapshotSessionDataCleanersAsync(_cleaners, cancellationToken);

    internal static async Task<IReadOnlyList<AgentSessionDataCleanerIdentity>> SnapshotSessionDataCleanersAsync(
        IServiceProviders<AgentServices.ISessionCleanerService>? providers, CancellationToken cancellationToken = default)
    {
        if (providers is null)
        {
            return [];
        }

        var result = new HashSet<AgentSessionDataCleanerIdentity>();
        var catalog = await providers.ListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var provider in catalog.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.State != ServiceProviderState.Active) continue;
            var descriptor = await provider.Service.DescribeAsync(cancellationToken).ConfigureAwait(false);
            var id = descriptor.Id?.Trim() ?? string.Empty;
            var package = provider.PackageId.Trim();
            if (id.Length is > 0 and <= 512 && package.Length is > 0 and <= 256)
                result.Add(new AgentSessionDataCleanerIdentity(package, id));
        }
        return result.ToArray();
    }

    private async Task DispatchPendingSessionCleanupAsync()
    {
        if (_cleaners is null)
        {
            return;
        }

        try
        {
            await AgentSessionCleanupDispatcher.DispatchAvailableNowAsync(_store, _cleaners).ConfigureAwait(false);
        }
        catch
        {
            // The ids-only jobs remain durable for startup or package-reactivation retry.
        }
    }

    internal AgentRunTransitionResult? TryTransitionRun(
        AgentDurableRunLease lease,
        AgentRunStatus status,
        string? summary,
        AgentSendSetupNotice? notice = null)
    {
        AgentRunTransitionResult? transition;
        lock (lease.SyncRoot)
        {
            transition = _store.TryTransitionRun(lease.Key, lease.Epoch, status, summary, notice);
            if (transition is null)
            {
                return null;
            }

            lease.AdvanceTo(transition.Run.Epoch);
            EnqueueLeaseNotification(
                lease,
                () => NotifyCompletedStreamingTurnsAndSessionChanged(
                    lease.Key.SessionId,
                    transition.CompletedStreamingTurns,
                    transition.ToolResultTurns,
                    transition.FailedUserTurn));
        }
        DrainLeaseNotifications(lease);
        return transition;
    }

    internal AgentUserTurnAdmissionResult AdmitUserTurn(
        AgentUserTurnAdmissionRequest request,
        IReadOnlyList<AgentSessionDataCleanerIdentity> cleaners,
        Action<AgentUserTurnAdmissionResult>? committed = null)
    {
        var result = _store.AdmitUserTurn(request, cleaners, committed);
        if (result.IsExisting)
        {
            return result;
        }

        NotifyRunAdmissionChanged(result);
        NotifyEndedChildren(result.EndedChildren);
        foreach (var deletedSessionId in result.Rollback?.DeletedSessionIds ?? [])
        {
            NotifySessionChanged(deletedSessionId);
        }
        return result;
    }

    internal async Task CompleteAdmissionCleanupAsync(AgentUserTurnAdmissionResult result)
    {
        if (result.IsExisting) return;
        var admitted = result.Run.Key;
        await PreparedTools.ReleaseSuspensionsAsync(item =>
            item.Run.SessionId == admitted.SessionId && item.Run.RunRevision < admitted.RunRevision
            || result.EndedChildren.Any(child => child.Run.Key == item.Run)
            || result.Rollback?.DeletedChildRuns.Contains(item.Run) == true).ConfigureAwait(false);
        if (result.Rollback?.DeletedSessionIds.Count > 0)
            await DispatchPendingSessionCleanupAsync().ConfigureAwait(false);
    }

    internal void AdmitNextQueuedInput()
    {
        if (_store.AdmitNextQueuedInput() is { } admission) NotifyRunAdmissionChanged(admission);
    }

    internal bool DeliverSteers(AgentDurableRunLease lease, bool completing)
    {
        IReadOnlyList<AgentTurnRecord> turns;
        lock (lease.SyncRoot)
        {
            turns = _store.DeliverSteers(lease.Key, lease.Epoch, completing);
            foreach (var turn in turns)
                EnqueueLeaseNotification(lease, () => NotifyTurnAndSessionChanged(lease.Key.SessionId, turn));
        }
        if (turns.Count != 0) DrainLeaseNotifications(lease);
        return turns.Count != 0;
    }

    internal AgentRunTransitionResult? TryBeginAdmittedRunExecution(
        AgentDurableRunLease lease,
        string summary)
    {
        AgentRunTransitionResult? transition;
        lock (lease.SyncRoot)
        {
            transition = _store.TryBeginAdmittedRunExecution(lease.Key, lease.Epoch, summary);
            if (transition is null)
            {
                return null;
            }
            lease.AdvanceTo(transition.Run.Epoch);
            EnqueueLeaseNotification(
                lease,
                () => NotifySessionChanged(lease.Key.SessionId));
        }
        DrainLeaseNotifications(lease);
        return transition;
    }

    internal Task<AgentRunStartPersistenceResult?> TryStartRunAsync(
        AgentDurableRunLease lease,
        string userMessage,
        IReadOnlyList<AgentStoredAttachment> attachments,
        Guid? rollbackAnchorTurnId,
        string runningSummary)
        => TryStartRunAsync(
            lease,
            Guid.NewGuid(),
            userMessage,
            attachments,
            rollbackAnchorTurnId,
            runningSummary);

    internal async Task<AgentRunStartPersistenceResult?> TryStartRunAsync(
        AgentDurableRunLease lease,
        Guid userTurnId,
        string userMessage,
        IReadOnlyList<AgentStoredAttachment> attachments,
        Guid? rollbackAnchorTurnId,
        string runningSummary)
    {
        var activeCleaners = rollbackAnchorTurnId is null
            ? []
            : await SnapshotSessionDataCleanersAsync().ConfigureAwait(false);
        AgentRunStartPersistenceResult? result;
        lock (lease.SyncRoot)
        {
            result = _store.TryStartRun(
                lease.Key,
                lease.Epoch,
                userTurnId,
                userMessage,
                attachments,
                rollbackAnchorTurnId,
                runningSummary,
                activeCleaners);
            if (result is null)
            {
                return null;
            }

            lease.AdvanceTo(result.Transition.Run.Epoch);
            EnqueueLeaseNotification(
                lease,
                () => NotifyRunStartChanged(
                    lease.Key.SessionId,
                    result.UserTurn,
                    result.Rollback is not null));
        }
        DrainLeaseNotifications(lease);

        if (result.Rollback is not null)
        {
            await CompleteSessionDeletionAsync(result.Rollback.DeletedSessionIds).ConfigureAwait(false);
        }

        return result;
    }

    internal AgentRunTransitionResult? TryStopRun(
        AgentDurableRunLease lease,
        string summary,
        bool cancelSessionInputs = true,
        AgentPreparedTools.StoppedRuns? stopped = null)
    {
        AgentRunStopPersistenceResult? transition;
        lock (lease.SyncRoot)
        {
            transition = _store.TryStopRunAndActivePermissions(
                lease.Key,
                lease.Epoch,
                summary,
                cancelSessionInputs);
            if (transition is null)
            {
                return null;
            }

            stopped?.Record(transition.Transition);
            lease.AdvanceTo(transition.Transition.Run.Epoch);
            EnqueueLeaseNotification(
                lease,
                () => NotifyCompletedStreamingTurnsAndSessionChanged(
                    lease.Key.SessionId,
                    transition.CompletedStreamingTurns,
                    transition.Transition.ToolResultTurns));
        }
        DrainLeaseNotifications(lease);
        NotifyEndedChildren(transition.Transition.EndedChildren);
        return transition.Transition;
    }

    private void NotifyEndedChildren(IReadOnlyList<AgentRunTransitionResult> children)
    {
        foreach (var child in children)
            NotifyCompletedStreamingTurnsAndSessionChanged(child.Run.Key.SessionId, child.CompletedStreamingTurns, child.ToolResultTurns);
    }

    internal AgentRunSuspensionResult? SuspendRun(
        AgentDurableRunLease lease,
        AgentRunSuspension suspension,
        string? summary)
    {
        AgentRunSuspensionResult? result;
        lock (lease.SyncRoot)
        {
            result = _store.SuspendRun(
                lease.Key,
                lease.Epoch,
                suspension,
                summary);
            if (result is not null)
            {
                lease.AdvanceTo(lease.Epoch + 1);
            }
        }
        return result;
    }

    internal AgentPermissionSuspensionPersistenceResult? SavePendingPermissionRequestAndSuspendRun(
        AgentPendingPermissionRequestRecord request,
        AgentDurableRunLease lease)
    {
        AgentPermissionSuspensionPersistenceResult? result;
        lock (lease.SyncRoot)
        {
            result = _store.SavePendingPermissionRequestAndSuspendRun(request, lease.Epoch);
            if (result is not null)
            {
                lease.AdvanceTo(lease.Epoch + 1);
            }
        }
        return result;
    }

    internal AgentRunSuspensionResult? SuspendRun(
        AgentDurableRunKey key,
        AgentRunSuspension suspension,
        string? summary)
        => _store.SuspendRun(key, suspension, summary);

    internal AgentChildJoinTransitionResult CompleteChildJoinTask(
        AgentDurableRunLease lease,
        string continuationToken,
        AgentChildJoinTask task,
        (string Workspace, AgentRunCheckpointRecord Checkpoint)? approval)
    {
        AgentChildJoinTransitionResult result;
        lock (lease.SyncRoot)
        {
            result = _store.CompleteChildJoinTask(
                lease.Key,
                lease.Epoch,
                continuationToken,
                task,
                approval);
            if (result.Epoch is { } epoch)
            {
                lease.AdvanceTo(epoch);
                EnqueueLeaseNotification(
                    lease,
                    () => NotifySessionChanged(lease.Key.SessionId));
            }
        }
        DrainLeaseNotifications(lease);
        return result;
    }

    internal AgentParentContinuationDispatchResult? TryClaimParentContinuationWork(
        string workId,
        AgentDurableRunLease lease,
        string continuationToken)
    {
        AgentParentContinuationDispatchResult? result;
        lock (lease.SyncRoot)
        {
            result = _store.TryClaimParentContinuationWork(
                workId,
                lease.Key,
                lease.Epoch,
                continuationToken);
            if (result is not null && result.Run.Epoch > lease.Epoch)
            {
                lease.AdvanceTo(result.Run.Epoch);
                EnqueueLeaseNotification(
                    lease,
                    () => NotifySessionChanged(lease.Key.SessionId));
            }
        }
        DrainLeaseNotifications(lease);
        return result;
    }

    internal bool MarkParentContinuationExecutionStarted(string workId)
        => _store.MarkParentContinuationExecutionStarted(workId);

    internal bool CompleteParentContinuationWork(string workId, bool failed, string? error)
        => _store.CompleteParentContinuationWork(workId, failed, error);

    internal bool RecordParentContinuationRetryPending(string workId, string error)
        => _store.RecordParentContinuationRetryPending(workId, error);

    internal AgentRunBudgetState ChargeRunBudget(
        AgentDurableRunLease lease,
        AgentRunBudgetCharge charge)
    {
        lock (lease.SyncRoot)
        {
            return _store.ChargeRunBudget(lease.Key, lease.Epoch, charge)
                   ?? throw new AgentRunTranscriptWriteRejectedException();
        }
    }

    public AgentTurnRecord UpdateTextTurn(Guid turnId, string content)
    {
        var turn = _store.UpdateTextTurn(turnId, content);
        NotifyTranscriptResetAndSessionChanged(turn.SessionId);
        NotifyTurnChanged(
            turn.SessionId,
            turn,
            new AgentTurnMutation(
                turn.SessionId,
                turn.TurnId,
                turn.ContentRevision,
                AgentTurnMutationKind.Replace,
                BaseContentLength: 0,
                content,
                turn.UpdatedAtUtc,
                turn));
        return turn;
    }

    internal AgentTurnRecord UpdateTextTurn(
        AgentDurableRunLease lease,
        Guid turnId,
        string content,
        bool runNotice = false)
    {
        AgentTurnWriteResult? result;
        lock (lease.SyncRoot)
        {
            result = _store.TryUpdateTextTurn(lease.Key, lease.Epoch, turnId, content, runNotice);
            if (result is not null)
            {
                EnqueueLeaseNotification(lease, () =>
                {
                    if (result.StructureChanged) NotifyTranscriptResetAndSessionChanged(lease.Key.SessionId);
                    NotifyTurnChanged(lease.Key.SessionId, result.Turn, CreateTurnMutation(result));
                });
            }
        }

        if (result is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }

        DrainLeaseNotifications(lease);
        return result.Turn;
    }

    internal AgentTurnRecord CompleteTextTurn(
        AgentDurableRunLease lease,
        Guid turnId)
    {
        AgentTurnWriteResult? result;
        lock (lease.SyncRoot)
        {
            result = _store.TryCompleteTextTurn(
                lease.Key,
                lease.Epoch,
                turnId);
            if (result is not null)
            {
                EnqueueLeaseNotification(lease, () => NotifyTurnChanged(
                    lease.Key.SessionId,
                    result.Turn,
                    CreateTurnMutation(result)));
            }
        }

        if (result is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }

        DrainLeaseNotifications(lease);
        return result.Turn;
    }

    public AgentTurnRecord AppendToolCallTurn(Guid sessionId, AgentMessageRole role, string callId, string toolId, string argumentsJson)
    {
        var turn = _store.AppendToolCallTurn(sessionId, role, callId, toolId, argumentsJson);
        NotifyTurnAndSessionChanged(sessionId, turn);
        return turn;
    }

    internal AgentTurnRecord AppendToolCallTurn(
        AgentDurableRunLease lease,
        AgentMessageRole role,
        string callId,
        string toolId,
        string argumentsJson)
    {
        AgentTurnRecord? turn;
        lock (lease.SyncRoot)
        {
            turn = _store.TryAppendToolCallTurn(
                lease.Key,
                lease.Epoch,
                role,
                callId,
                toolId,
                argumentsJson);
            if (turn is not null)
            {
                EnqueueLeaseNotification(
                    lease,
                    () => NotifyTurnAndSessionChanged(lease.Key.SessionId, turn));
            }
        }

        if (turn is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }

        DrainLeaseNotifications(lease);
        return turn;
    }

    public AgentTurnRecord AppendToolResultTurn(
        Guid sessionId,
        string callId,
        string toolId,
        string? argumentsJson,
        string? content,
        string? resultSummary,
        string? structuredPayloadJson,
        string? sourcesJson,
        bool wasTruncated,
        bool isError,
        string? errorCode,
        string? backendId,
        string? presentationPayloadJson = null)
    {
        var turn = _store.AppendToolResultTurn(
            sessionId,
            callId,
            toolId,
            argumentsJson,
            content,
            resultSummary,
            structuredPayloadJson,
            sourcesJson,
            wasTruncated,
            isError,
            errorCode,
            backendId,
            presentationPayloadJson);
        NotifyTurnAndSessionChanged(sessionId, turn);
        return turn;
    }

    internal AgentTurnRecord AppendToolResultTurn(
        AgentDurableRunLease lease,
        string callId,
        string toolId,
        string? argumentsJson,
        string? content,
        string? resultSummary,
        string? structuredPayloadJson,
        string? sourcesJson,
        bool wasTruncated,
        bool isError,
        string? errorCode,
        string? backendId,
        string? presentationPayloadJson = null)
    {
        AgentTurnRecord? turn;
        lock (lease.SyncRoot)
        {
            turn = _store.TryAppendToolResultTurn(
                lease.Key,
                lease.Epoch,
                callId,
                toolId,
                argumentsJson,
                content,
                resultSummary,
                structuredPayloadJson,
                sourcesJson,
                wasTruncated,
                isError,
                errorCode,
                backendId,
                presentationPayloadJson);
            if (turn is not null)
            {
                EnqueueLeaseNotification(
                    lease,
                    () => NotifyTurnAndSessionChanged(lease.Key.SessionId, turn));
            }
        }

        if (turn is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }

        DrainLeaseNotifications(lease);
        return turn;
    }

    public AgentRunCheckpointRecord SaveCheckpoint(Guid sessionId, long runRevision, AgentRunStatus status, string? summary)
    {
        var result = _store.SaveCheckpointWithCompletedTurns(
            sessionId,
            runRevision,
            status,
            summary);
        NotifyCompletedStreamingTurnsAndSessionChanged(
            sessionId,
            result.CompletedStreamingTurns,
            result.ToolResultTurns);
        return result.Checkpoint;
    }

    internal void PublishCommittedCheckpoint(AgentCheckpointPersistenceResult result)
    {
        NotifyCompletedStreamingTurnsAndSessionChanged(
            result.Checkpoint.SessionId,
            result.CompletedStreamingTurns,
            result.ToolResultTurns);
    }

    internal void PublishCommittedSessionChanged(Guid sessionId)
        => NotifySessionChanged(sessionId);

    internal void PublishCommittedPermissionDecision(
        AgentCheckpointPersistenceResult finalization,
        AgentTurnRecord toolResultTurn)
    {
        QueueSessionNotification(finalization.Checkpoint.SessionId, () =>
        {
            DispatchCompletedStreamingTurns(
                finalization.Checkpoint.SessionId,
                finalization.CompletedStreamingTurns);
            DispatchTurnChanged(
                finalization.Checkpoint.SessionId,
                toolResultTurn);
            foreach (var terminalizedTurn in finalization.ToolResultTurns)
            {
                if (terminalizedTurn.TurnId != toolResultTurn.TurnId)
                {
                    DispatchTurnChanged(finalization.Checkpoint.SessionId, terminalizedTurn);
                }
            }
            DispatchSessionChanged(finalization.Checkpoint.SessionId);
        });
    }

    internal AgentDurableRunRecord ReserveRun(Guid sessionId, string profileId, string userMessage)
        => _store.ReserveRun(sessionId, profileId, userMessage);

    public AgentSessionContextCheckpointRecord SaveSessionContextCheckpoint(
        Guid sessionId,
        Guid? firstOmittedTurnId,
        Guid? lastOmittedTurnId,
        int omittedTurnCount,
        string summaryText,
        string? detailsJson)
    {
        var checkpoint = _store.SaveSessionContextCheckpoint(
            sessionId,
            firstOmittedTurnId,
            lastOmittedTurnId,
            omittedTurnCount,
            summaryText,
            detailsJson);
        NotifySessionChanged(sessionId);
        return checkpoint;
    }

}

internal sealed class AgentSessionOperationException(string message)
    : InvalidOperationException(message);
