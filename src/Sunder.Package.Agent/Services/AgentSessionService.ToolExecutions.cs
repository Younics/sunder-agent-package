using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentSessionService
{
    internal AgentToolExecutionRecord? GetToolExecution(Guid executionId)
        => _store.GetToolExecution(executionId);

    internal AgentToolResult? GetToolExecutionResult(Guid executionId)
        => _store.GetToolExecutionResult(executionId);

    // Only a pending receipt needs a retry. An already recorded or removed
    // invocation needs no further work from its owner.
    internal bool TryObserveCommand(AgentToolNotice notice, ShellObservation observation)
    {
        var (pending, turn) = _store.ObserveCommand(notice, observation);
        if (turn is not null)
            NotifyTurnAndSessionChanged(turn.SessionId, turn, new AgentTurnMutation(turn.SessionId, turn.TurnId,
                turn.ContentRevision, AgentTurnMutationKind.Replace, 0, null, turn.UpdatedAtUtc, turn));
        return !pending;
    }

    internal AgentRunCheckpointRecord WaitForQuestion(AgentDurableRunLease lease, Guid questionId)
    {
        AgentRunCheckpointRecord checkpoint;
        lock (lease.SyncRoot)
        {
            checkpoint = _store.WaitForQuestion(lease.Key, lease.Epoch, questionId)
                ?? throw new AgentRunTranscriptWriteRejectedException();
            lease.AdvanceTo(lease.Epoch + 1);
            EnqueueLeaseNotification(lease, () => NotifySessionChanged(lease.Key.SessionId));
        }
        DrainLeaseNotifications(lease);
        return checkpoint;
    }

    internal Guid AnswerQuestion(Guid sessionId, long revision, Guid questionId, string answer)
    {
        var (runId, result) = _store.AnswerQuestion(sessionId, revision, questionId, answer);
        if (result is not null) NotifyTurnAndSessionChanged(sessionId, result);
        return runId;
    }

    internal AgentTranscriptToolDetailRecord? GetTranscriptToolDetail(
        AgentTranscriptToolDetailRequest request)
    {
        var detail = _store.GetTranscriptToolDetail(request);
        if (detail is not { ToolOwnerPackageId: AgentDelegationProtocol.SubagentsPackage,
                            ToolId: "task" or "delegate_tasks", ToolExecutionId: { } executionId }) return detail;
        var children = _store.ListRecordedChildRuns(executionId);
        if (children.Count == 0) return detail;
        JsonObject payload;
        try
        {
            payload = detail.StructuredPayloadJson is { } json
                ? JsonNode.Parse(json) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (JsonException)
        {
            payload = new JsonObject();
        }
        payload["recordedChildRuns"] = JsonSerializer.SerializeToNode(children);
        var interrupted = children.Any(child => child.ParentInterrupted)
            || detail.Status is AgentToolExecutionStatus.Ambiguous or AgentToolExecutionStatus.Failed;
        return detail with
        {
            StructuredPayloadJson = payload.ToJsonString(),
            OutputText = interrupted
                ? (DescribeInterruptedDelegation(children) + "\n\n" + detail.OutputText).Trim() : detail.OutputText,
        };
    }

    internal string DescribeInterruptedDelegation(Guid executionId)
        => DescribeInterruptedDelegation(_store.ListRecordedChildRuns(executionId, interruptionsOnly: true));

    private string DescribeInterruptedDelegation(IReadOnlyList<AgentRecordedChildLink> children)
    {
        var text = new System.Text.StringBuilder();
        foreach (var child in children)
        {
            text.Append($"\nChild transcript {child.SessionId:D} ({child.Title}), revision {child.RunRevision}: ")
                .Append(child.Status).Append(". ").Append(child.Summary);
            text.Append(_store.DescribeRecordedChildWork(child.SessionId, child.RunRevision));
            if (child.Status == AgentRunStatus.Completed && _store.ReadChildResponse(child.SessionId, child.RunRevision) is { } response)
                text.Append("\nChild response: ").Append(response);
        }
        return text.ToString();
    }

    public Task<AgentTranscriptToolDetailRecord?> LoadToolDetailAsync(
        AgentTranscriptToolDetailRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GetTranscriptToolDetail(request));
    }

    internal IReadOnlyList<AgentToolExecutionPreparationResult> PrepareToolExecutions(
        AgentDurableRunLease lease,
        IReadOnlyList<AgentToolExecutionPreparation> preparations)
    {
        IReadOnlyList<AgentToolExecutionPreparationResult>? results;
        lock (lease.SyncRoot)
        {
            results = _store.TryPrepareToolExecutions(lease.Key, lease.Epoch, preparations);
            if (results is not null)
            {
                foreach (var result in results)
                {
                    EnqueueLeaseNotification(
                        lease,
                        () => NotifyTurnAndSessionChanged(lease.Key.SessionId, result.ToolCallTurn));
                }
            }
        }

        if (results is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }
        DrainLeaseNotifications(lease);
        return results;
    }

    internal AgentToolExecutionStartResult StartToolExecution(
        AgentDurableRunLease lease,
        Guid executionId,
        string invocationFingerprint)
    {
        AgentToolExecutionStartResult? result;
        lock (lease.SyncRoot)
        {
            result = _store.TryStartToolExecution(
                lease.Key,
                lease.Epoch,
                executionId,
                invocationFingerprint);
        }

        return result ?? throw new AgentRunTranscriptWriteRejectedException();
    }

    internal void PublishToolExecutionStarted(
        AgentDurableRunLease lease,
        AgentTurnRecord toolCallTurn)
    {
        lock (lease.SyncRoot)
        {
            EnqueueLeaseNotification(
                lease,
                () => NotifyTurnChanged(lease.Key.SessionId, toolCallTurn));
        }
        DrainLeaseNotifications(lease);
    }

    internal AgentTurnRecord CompleteToolExecution(
        AgentDurableRunLease lease,
        Guid executionId,
        AgentToolExecutionStatus status,
        AgentToolResult result,
        string outcomeCode,
        bool allowPreparedReadOnlyCompletion = false,
        AgentPendingPermissionRequestRecord? permissionRequest = null,
        AgentPendingPermissionStatus? permissionStatus = null)
    {
        AgentToolExecutionCompletionResult? completion;
        lock (lease.SyncRoot)
        {
            completion = _store.TryCompleteToolExecution(
                lease.Key,
                lease.Epoch,
                executionId,
                status,
                result,
                outcomeCode,
                allowPreparedReadOnlyCompletion,
                permissionRequest,
                permissionStatus);
            if (completion is not null)
            {
                EnqueueLeaseNotification(
                    lease,
                    () => NotifyTurnAndSessionChanged(
                        lease.Key.SessionId,
                        completion.ToolResultTurn));
            }
        }

        if (completion is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }
        DrainLeaseNotifications(lease);
        return completion.ToolResultTurn;
    }

    internal AgentRunSuspensionResult SuspendRunAndCompleteToolExecution(
        AgentDurableRunLease lease,
        AgentRunSuspension suspension,
        string? suspensionSummary,
        Guid executionId,
        AgentToolResult result,
        string outcomeCode,
        AgentPendingPermissionRequestRecord? permissionRequest = null)
    {
        AgentToolExecutionSuspensionResult? persisted;
        lock (lease.SyncRoot)
        {
            persisted = _store.SuspendRunAndCompleteToolExecution(
                lease.Key,
                lease.Epoch,
                suspension,
                suspensionSummary,
                executionId,
                result,
                outcomeCode,
                permissionRequest);
            if (persisted is not null)
            {
                lease.AdvanceTo(lease.Epoch + 1);
                EnqueueLeaseNotification(
                    lease,
                    () => NotifyTurnAndSessionChanged(
                        lease.Key.SessionId,
                        persisted.Completion.ToolResultTurn));
            }
        }

        if (persisted is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }
        DrainLeaseNotifications(lease);
        return persisted.Suspension;
    }

    internal AgentTurnRecord? TryReplaceChildSuspensionToolResult(
        AgentDurableRunLease lease,
        string callId,
        AgentToolResult result)
    {
        AgentTurnRecord? turn;
        lock (lease.SyncRoot)
        {
            turn = _store.TryReplaceChildSuspensionToolResult(
                lease.Key,
                lease.Epoch,
                callId,
                result);
            if (turn is not null)
            {
                EnqueueLeaseNotification(
                    lease,
                    () => NotifyTurnAndSessionChanged(lease.Key.SessionId, turn));
            }
        }

        DrainLeaseNotifications(lease);
        return turn;
    }
}
