using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent;

// For optional lookups. Dispatch certainty and recovery
// of a mutation are separate decisions owned by the operation.
internal static partial class AgentProviderAvailability
{
    // A missing optional catalog is different from losing an entry in one.
    internal static bool IsCatalogUnavailable(SunderRpcException error, CancellationToken caller)
        => !caller.IsCancellationRequested && error.Error.Kind == SunderRpcErrorKind.Unavailable
           && !error.IsHandlerFailure && !error.IsAppStopping;

    internal static bool IsUnavailable(SunderRpcException error, CancellationToken caller = default)
        => !caller.IsCancellationRequested && (error.IsBindingRetired || IsCatalogUnavailable(error, caller));

    internal static bool IsUnavailable(Exception error, CancellationToken retirement, CancellationToken caller)
        => error is SunderRpcException rpc && IsUnavailable(rpc, caller)
           || !caller.IsCancellationRequested && retirement.IsCancellationRequested
              && error is OperationCanceledException or SunderRpcException { Error.Kind: SunderRpcErrorKind.Cancelled };
}
