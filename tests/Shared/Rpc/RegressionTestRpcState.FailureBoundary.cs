using System.Text.Json;
using Sunder.Package.Agent.TestSupport;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tests;

internal sealed partial class RegressionTestRpcState
{
    private void FaultProvider(Entry entry, string code)
    {
        lock (_gate)
        {
            if (!entry.Active) return;
            entry.Active = false;
            entry.Retirement.Cancel();
            var snapshot = entry.Snapshot with
            {
                CatalogRevision = ++_revision,
                State = SunderRpcProviderState.Faulted,
                FaultCode = code,
            };
            Publish(new SunderRpcCatalogEvent(_revision, ++_sequence, SunderRpcCatalogEventKind.Faulted, snapshot));
            if (entry.ActiveCalls == 0) entry.Drained.TrySetResult();
        }
    }

    private void ValidateProviderOutput(Entry entry, string serviceId, string methodId, JsonElement payload)
    {
        try { ValidatePayload(entry, serviceId, methodId, payload, output: true); }
        catch (SunderRpcException exception)
        {
            Volatile.Write(ref _lastInvocationFailure, exception);
            if (!_workerStyleProviderBoundary) throw;
            // A malformed success frame is an actual protocol violation.
            const string code = "rpc.provider.invalid-output";
            FaultProvider(entry, code);
            throw TestRpcInvocation.Dispatched(entry.Descriptor.FindService(serviceId)!.FindMethod(methodId)!,
                new(SunderRpcErrorKind.ProviderFaulted, code, "The provider returned output that violates its contract."));
        }
    }

    private Exception ProjectProviderFailure(
        Entry entry,
        string serviceId,
        string methodId,
        Exception exception,
        SunderRpcInvocationContext context)
        => _workerStyleProviderBoundary
            ? TestRpcInvocation.ProjectFailure(entry.Descriptor.FindService(serviceId)!.FindMethod(methodId)!, context, exception)
            : exception;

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
