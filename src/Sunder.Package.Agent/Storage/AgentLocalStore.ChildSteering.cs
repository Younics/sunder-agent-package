using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal const string ChildSteerCaller = ":parent-task";

    private static (Guid RunId, string Message, string? TaskId)? ReadChildSteer(
        SqliteConnection connection, SqliteTransaction transaction, Guid executionId)
        => AgentToolArgumentObject.TryParse(GetToolArgumentsJson(connection, transaction, executionId), out var args, out _)
            && args!.TryReadRequiredString(AgentDelegationProtocol.SteerRunArgument, out var target, out _)
            && Guid.TryParseExact(target, "D", out var runId) && runId != Guid.Empty
            && args.TryReadRequiredString("prompt", out var message, out _) && message is not null
            && args.TryReadOptionalString("task_id", out var taskId, out _)
            ? (runId, message, taskId) : null;

    private static bool OwnsChildSteer(SqliteConnection connection, SqliteTransaction transaction,
        AgentToolExecutionRecord execution, StoredSessionInput input, AgentDurableRunRecord? recipient = null)
    {
        if (execution is not { ToolId: "task", OwnerPackageId: AgentDelegationProtocol.SubagentsPackage }
            || ReadChildSteer(connection, transaction, execution.ExecutionId) is not { } steer) return false;
        recipient ??= GetRun(connection, transaction, steer.RunId);
        return recipient?.WorkspaceId is { } workspace && recipient.Key.RunId == steer.RunId
            && input.Matches(recipient.Key.SessionId, recipient.ProfileId, workspace, AgentInputMode.Steer,
                recipient.Key.RunRevision, steer.Message)
            && (input.Receipt.State == AgentInputState.Pending && recipient.FinishedAtUtc is null
                || input.Receipt.State == AgentInputState.Delivered && input.Receipt.RunId == steer.RunId)
            && GetChildInWorkspace(connection, transaction, execution, recipient) is not null;
    }

    internal AgentChildRunResult SteerChild(AgentChildRunRequest request)
    {
        using var connection = CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        EnsureRuntimeGenerationCurrent(connection, transaction);

        var parent = GetRun(connection, transaction, request.ParentRunId);
        var execution = GetToolExecutionByCallId(connection, transaction, request.ParentRunId,
            request.ParentRunRevision, request.ParentToolCallId);
        if (parent?.Key != new AgentDurableRunKey(request.ParentRunId, request.ParentSessionId, request.ParentRunRevision)
            || parent.Status != AgentDurableRunStatus.Running || parent.WorkspaceId != request.WorkspaceId
            || GetSession(connection, transaction, request.ParentSessionId)?.WorkspaceId != request.WorkspaceId
            || HasNewerRun(connection, transaction, request.ParentSessionId, request.ParentRunRevision)
            || execution is not { ToolId: "task", Status: AgentToolExecutionStatus.Started, OwnerPackageId: AgentDelegationProtocol.SubagentsPackage }
            || execution.SessionId != request.ParentSessionId)
            return Rejected("The delegating task call is no longer active.");

        // Take the target from the already-recorded tool call, never from a latest-session lookup.
        if (ReadChildSteer(connection, transaction, execution.ExecutionId) is not { } steer
            || steer.Message != request.UserMessage || steer.TaskId != request.TaskId)
            return Rejected("The steering request does not match the recorded task.");

        var recipient = GetRun(connection, transaction, steer.RunId);
        if (recipient is null || recipient.WorkspaceId != request.WorkspaceId || recipient.ProfileId != request.ChildProfile.ProfileId
            || recipient.Status is AgentDurableRunStatus.AwaitingParent or AgentDurableRunStatus.PreparingInline)
            return Rejected("No compatible child run is available for this task.");
        var child = GetSession(connection, transaction, recipient.Key.SessionId);
        if (child?.ParentSessionId != request.ParentSessionId || child.WorkspaceId != request.WorkspaceId
            || child.ProfileId != recipient.ProfileId || child.AgentKind is not ("subagent" or AgentDelegationProtocol.BackgroundChild)
            || steer.TaskId is { } taskId && !string.Equals(taskId.Trim(), child.TaskId, StringComparison.OrdinalIgnoreCase)
                && !(Guid.TryParse(taskId, out var sessionId) && sessionId == child.SessionId))
            return Rejected("No compatible child run is available for this task.");

        // The receipt is keyed by this tool execution. A duplicate RPC cannot enqueue twice;
        // closing/replacing the addressed revision cancels any undelivered steer.
        try
        {
            var receipt = WriteSessionInput(connection, transaction, ChildSteerCaller, execution.ExecutionId,
                child.SessionId, recipient.ProfileId, request.WorkspaceId, AgentInputMode.Steer, recipient.Key.RunRevision, request.UserMessage);
            if (receipt.State == AgentInputState.Delivered && receipt.RunId != recipient.Key.RunId)
                return Rejected("The steering receipt belongs to a different run.");
            transaction.Commit();
            return receipt.State == AgentInputState.Cancelled ? Rejected("The child run ended before delivery.")
                : new(child.SessionId, AgentRunStatus.Running,
                    receipt.State == AgentInputState.Delivered ? "Steering already delivered." : "Steering accepted for the child's next input boundary.",
                    Title: child.Title);
        }
        catch (AgentUserTurnAdmissionException error)
        {
            return Rejected(error.Message);
        }
        catch (AgentUserTurnConflictException)
        {
            return Rejected("The steering receipt does not match this task.");
        }
    }

    private static AgentChildRunResult Rejected(string message) => new(Guid.Empty, AgentRunStatus.Failed, message);
}
