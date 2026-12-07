using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Services;

internal sealed class AgentWorkspaceNotReadyException() : InvalidOperationException(
    "The execution target is not ready to read the workspace instructions. Open Agent Workspaces, check the selected target and folder, then retry.");

internal sealed class AgentDelegationDeadlineException(SunderRpcException cause) : Exception(
    "Delegation timed out after dispatch. The recorded child work was not replayed.", cause);

internal static class AgentFailurePresentationPolicy
{
    internal const string StreamInterruptedMarkdown =
        "### Response stream interrupted\n\nThe response stream was interrupted before it completed. You can retry or continue this session.";
    internal const string StreamInterruptedSummary = "The response stream was interrupted.";
    internal const string GenericFailureMarkdown =
        "### Agent run failed\n\nThe agent run could not be completed. You can retry or continue this session.";
    internal const string GenericFailureSummary = "The agent run could not be completed.";
    internal const string DeadlineInterruptedMarkdown =
        "### Response timed out\n\nThe provider response exceeded its RPC deadline. Recorded tool results are preserved. You can continue this session.";

    private static readonly FailurePresentation StreamInterrupted = new(
        StreamInterruptedMarkdown,
        StreamInterruptedSummary,
        AgentRunStatus.Interrupted,
        AgentLifecycleEventKind.RunInterrupted);

    private static readonly FailurePresentation GenericFailure = new(
        GenericFailureMarkdown,
        GenericFailureSummary,
        AgentRunStatus.Failed,
        AgentLifecycleEventKind.RunFailed);

    internal static FailurePresentation Create(Exception exception, bool delegating = false)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is AgentWorkspaceNotReadyException workspace)
            return new($"### Workspace unavailable\n\n{workspace.Message}", workspace.Message,
                AgentRunStatus.Failed, AgentLifecycleEventKind.RunFailed);
        if (IsStreamQueueLimit(exception)) return StreamInterrupted;
        if (!IsDeadline(exception)) return GenericFailure;
        return delegating || exception is AgentDelegationDeadlineException
            ? new("### Delegation timed out\n\nOpen the delegated task to see its child session and recorded tool results. "
                + "**Continue from recorded work** in your next message. Check any unconfirmed edits before requesting them again.",
                "Delegation timed out; recorded work is preserved.", AgentRunStatus.Interrupted, AgentLifecycleEventKind.RunInterrupted)
            : new(DeadlineInterruptedMarkdown, "The provider response exceeded its RPC deadline.",
                AgentRunStatus.Interrupted, AgentLifecycleEventKind.RunInterrupted);
    }

    internal static bool IsDeadline(Exception exception)
        => ContainsRpcFailure(exception, error => error.Kind == SunderRpcErrorKind.DeadlineExceeded
            && error.Code is "rpc.call.deadline-exceeded" or "rpc.provider.deadline-exceeded");

    internal static bool IsStreamQueueLimit(Exception exception)
        => ContainsRpcFailure(exception, error => error.Code == AgentChatFailureProjection.StreamQueueLimitErrorCode);

    private static bool ContainsRpcFailure(Exception exception, Func<SunderRpcError, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.TryPop(out var current))
        {
            if (current is SunderRpcException rpcException
                && predicate(rpcException.Error))
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                for (var index = aggregate.InnerExceptions.Count - 1; index >= 0; index--)
                {
                    pending.Push(aggregate.InnerExceptions[index]);
                }
            }
            else if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }

    internal sealed record FailurePresentation(
        string Markdown,
        string CheckpointSummary,
        AgentRunStatus Status,
        AgentLifecycleEventKind LifecycleEventKind)
    {
        public bool IsInterrupted => Status == AgentRunStatus.Interrupted;
    }
}
