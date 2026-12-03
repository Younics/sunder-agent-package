using System.Reflection;
using System.Text.Json;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tests;

internal sealed partial class RegressionTestRpcState
{
    private static readonly Func<SunderRpcException, bool> IsHostAuthenticated = typeof(SunderRpcException)
        .GetProperty("IsHostAuthenticated", BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!
        .CreateDelegate<Func<SunderRpcException, bool>>();
    private static readonly Func<SunderRpcInvocationContext, bool> RequiredReferenceRetired = typeof(SunderRpcInvocationContext)
        .GetProperty("RequiredReferenceRetired", BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!
        .CreateDelegate<Func<SunderRpcInvocationContext, bool>>();

    private void ValidateProviderOutput(Entry entry, string serviceId, string methodId, JsonElement payload)
    {
        try { ValidatePayload(entry, serviceId, methodId, payload, output: true); }
        catch (Exception exception)
        {
            Volatile.Write(ref _lastInvocationFailure, exception);
            var projected = ProjectProviderFailure(entry, serviceId, methodId, exception);
            if (ReferenceEquals(projected, exception)) throw;
            throw projected;
        }
    }

    private Exception ProjectProviderFailure(
        Entry entry,
        string serviceId,
        string methodId,
        Exception exception,
        SunderRpcInvocationContext? context = null)
    {
        if (!_workerStyleProviderBoundary
            || exception is SunderRpcException
            {
                Error.Kind: SunderRpcErrorKind.Domain,
            } rpcException
            && !IsHostAuthenticated(rpcException)
            && entry.Descriptor.FindService(serviceId)?.FindMethod(methodId)?.Errors.Contains(
                rpcException.Error.Code,
                StringComparer.Ordinal) == true)
        {
            return exception;
        }

        // Match the negotiated Worker outcome only for this invocation. A
        // provider throwing its own cancellation still crosses the fault boundary.
        if (exception is OperationCanceledException && context is not null && RequiredReferenceRetired(context))
        {
            return new SunderRpcException(new SunderRpcError(
                SunderRpcErrorKind.Unavailable, "rpc.provider.unavailable",
                "The provider could not complete the RPC operation because a required service is unavailable.",
                SunderRpcDispatchState.PossiblyDispatched, SunderRpcRetrySafety.Unsafe));
        }

        return new SunderRpcException(new SunderRpcError(
            SunderRpcErrorKind.ProviderFaulted,
            "rpc.provider.handler-fault",
            "The process provider handler failed."));
    }

    private static void ValidatePayload(
        Entry entry,
        string serviceId,
        string methodId,
        JsonElement payload,
        bool output)
    {
        var method = entry.Descriptor.FindService(serviceId)?.FindMethod(methodId);
        var schemaReference = output ? method?.OutputSchemaReference : method?.RequestSchemaReference;
        string? error = null;
        if (schemaReference is null
            || !entry.Descriptor.IsValid(schemaReference, payload, out error))
        {
            throw new SunderRpcException(new SunderRpcError(
                SunderRpcErrorKind.Validation,
                "test.rpc.schema-validation",
                $"The RPC {(output ? "output" : "request")} does not match "
                + $"'{entry.Descriptor.ContractId}/{serviceId}/{methodId}': {error ?? "method not found"}"));
        }
    }
}
