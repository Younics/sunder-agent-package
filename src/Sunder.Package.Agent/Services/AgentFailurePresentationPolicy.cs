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
        => AgentProviderFailureClassifier.Causes(exception).Any(cause => cause is SunderRpcException rpc
            && rpc.Error.Kind == SunderRpcErrorKind.DeadlineExceeded
            && rpc.Error.Code is "rpc.call.deadline-exceeded" or "rpc.provider.deadline-exceeded");

    internal static bool IsStreamQueueLimit(Exception exception)
        => AgentProviderFailureClassifier.RpcRecoveryBlock(exception) == AgentChatFailureProjection.StreamQueueLimitErrorCode;

    internal sealed record FailurePresentation(
        string Markdown,
        string CheckpointSummary,
        AgentRunStatus Status,
        AgentLifecycleEventKind LifecycleEventKind)
    {
        public bool IsInterrupted => Status == AgentRunStatus.Interrupted;
    }
}
