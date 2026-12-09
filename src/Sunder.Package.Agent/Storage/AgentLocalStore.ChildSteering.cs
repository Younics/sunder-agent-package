using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal const string ChildSteerCaller = ":parent-task";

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
            || HasNewerRun(connection, transaction, request.ParentSessionId, request.ParentRunRevision)
            || execution is not { ToolId: "task", Status: AgentToolExecutionStatus.Started, OwnerPackageId: AgentDelegationProtocol.SubagentsPackage })
            return Rejected("The delegating task call is no longer active.");

        // Take the target from the already-recorded tool call, never from a latest-session lookup.
        if (!AgentToolArgumentObject.TryParse(GetToolArgumentsJson(connection, transaction, execution.ExecutionId), out var args, out _)
            || !args!.TryReadRequiredString(AgentDelegationProtocol.SteerRunArgument, out var target, out _)
            || !Guid.TryParseExact(target, "D", out var runId) || runId == Guid.Empty
            || !args.TryReadRequiredString("prompt", out var message, out _) || message != request.UserMessage
            || !args.TryReadOptionalString("task_id", out var taskId, out _) || taskId != request.TaskId)
            return Rejected("The steering request does not match the recorded task.");

        var recipient = GetRun(connection, transaction, runId);
        if (recipient is null || recipient.WorkspaceId != request.WorkspaceId || recipient.ProfileId != request.ChildProfile.ProfileId
            || recipient.Status is AgentDurableRunStatus.AwaitingParent or AgentDurableRunStatus.PreparingInline)
            return Rejected("No compatible child run is available for this task.");
        var child = GetSession(connection, transaction, recipient.Key.SessionId);
        if (child?.ParentSessionId != request.ParentSessionId || child.WorkspaceId != request.WorkspaceId
            || child.ProfileId != recipient.ProfileId || child.AgentKind is not ("subagent" or AgentDelegationProtocol.BackgroundChild)
            || taskId is not null && !string.Equals(taskId.Trim(), child.TaskId, StringComparison.OrdinalIgnoreCase)
                && !(Guid.TryParse(taskId, out var sessionId) && sessionId == child.SessionId))
            return Rejected("No compatible child run is available for this task.");

        // The receipt is keyed by this tool execution. A duplicate RPC cannot enqueue twice;
        // closing/replacing the addressed revision cancels any undelivered steer.
        try
        {
            var receipt = WriteSessionInput(connection, transaction, ChildSteerCaller, execution.ExecutionId,
                child.SessionId, recipient.ProfileId, request.WorkspaceId, AgentInputMode.Steer, recipient.Key.RunRevision, request.UserMessage);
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
    }

    private static AgentChildRunResult Rejected(string message) => new(Guid.Empty, AgentRunStatus.Failed, message);
}
