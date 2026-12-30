using System.Net.Http;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Shared.Presentation;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class PresentationExceptionPolicy
{
    public static bool IsFatal(Exception exception)
        => AgentServiceExceptionPolicy.IsFatal(exception);

    public static bool IsExpectedOperationFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (IsFatal(exception))
        {
            return false;
        }

        if (exception is OperationCanceledException
            or ObjectDisposedException
            or PresentationOperationException
            or TimeoutException
            or HttpRequestException
            or UnauthorizedAccessException
            or IOException)
        {
            return true;
        }

        if (exception is SunderRpcException rpcException)
        {
            return rpcException.Error.Kind is SunderRpcErrorKind.Domain
                or SunderRpcErrorKind.PermissionDenied
                or SunderRpcErrorKind.NotFound
                or SunderRpcErrorKind.Validation
                or SunderRpcErrorKind.Cancelled
                or SunderRpcErrorKind.ResourceExhausted
                or SunderRpcErrorKind.Unavailable
                or SunderRpcErrorKind.ProviderFaulted
                or SunderRpcErrorKind.StaleEndpoint
                or SunderRpcErrorKind.DeadlineExceeded;
        }

        return exception is AggregateException aggregate
               && aggregate.InnerExceptions.Count > 0
               && aggregate.InnerExceptions.All(IsExpectedOperationFailure);
    }
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed class PresentationOperationException : InvalidOperationException
{
    public PresentationOperationException(string message)
        : base(message)
    {
    }

    public PresentationOperationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
