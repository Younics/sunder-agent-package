using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Services;

internal static class AgentChatFailureProjection
{
    internal const string StreamQueueLimitErrorCode = AgentProviderFailureClassifier.StreamQueueLimitErrorCode;
    internal const string UnsafeRpcFailureErrorCode = AgentProviderFailureClassifier.UnsafeRpcFailureErrorCode;

    internal static AgentChatErrorEvent CreateErrorEvent(AgentChatProviderException exception)
    {
        var normalized = AgentProviderFailureClassifier.Normalize(exception);
        var code = AgentProviderFailureClassifier.RpcRecoveryBlock(exception) ?? normalized.ErrorCode ?? "provider-error";
        return new(code, normalized.Message, normalized.Content, normalized.FailureKind,
            normalized.StatusCode, normalized.RetryAfterMilliseconds);
    }

    internal static SunderRpcException? CreateProjectedRpcException(AgentChatErrorEvent error)
    {
        var kind = error.ErrorCode switch
        {
            StreamQueueLimitErrorCode => SunderRpcErrorKind.ResourceExhausted,
            UnsafeRpcFailureErrorCode => SunderRpcErrorKind.Unavailable,
            _ => (SunderRpcErrorKind?)null,
        };
        return kind is null
            ? null
            : new SunderRpcException(new SunderRpcError(
                kind.Value,
                error.ErrorCode,
                error.ErrorMessage,
                SunderRpcDispatchState.PossiblyDispatched,
                SunderRpcRetrySafety.Unsafe));
    }

    internal static AgentChatProviderException CreateProviderException(AgentChatErrorEvent error)
        => new(
            error.ErrorMessage,
            error.ErrorContent,
            error.ErrorCode,
            CreateProjectedRpcException(error))
        {
            FailureKind = error.ErrorFailureKind,
            StatusCode = error.StatusCode,
            RetryAfterMilliseconds = error.RetryAfterMilliseconds,
        };
}
