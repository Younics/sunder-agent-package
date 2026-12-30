using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Shared.Execution;

// The descriptor is a policy snapshot. The generated reference retains the
// authority of the exact selection throughout the operation.
internal sealed record BoundExecutionTarget(
    ServiceReference<IExecutionTargetService> Reference, AgentExecutionTargetDescriptor Descriptor)
{
    internal IExecutionTargetService Service => Reference.Service;

    internal static async ValueTask<BoundExecutionTarget?> AcquireTargetAsync(
        ServiceReference<IExecutionTargetService>? selectedReference,
        AgentWorkspaceBindingRecord binding, CancellationToken cancellationToken)
    {
        if (selectedReference is null) return null;
        var retired = selectedReference.RetirementToken;
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, retired);
        try
        {
            await selectedReference.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
            var descriptor = await selectedReference.Service.DescribeAsync(invocation.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (retired.IsCancellationRequested) return null;
            return string.Equals(descriptor.TargetId, binding.ContributionId, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(descriptor.TargetKind, binding.ContributionId, StringComparison.OrdinalIgnoreCase)
                ? new(selectedReference, descriptor) : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception error) when (AgentProviderAvailability.IsUnavailable(error, retired, cancellationToken))
        {
            return null;
        }
    }

    internal static async ValueTask<TResult> InvokeTargetAsync<TResult>(
        BoundExecutionTarget target, CancellationToken cancellationToken,
        Func<BoundExecutionTarget, CancellationToken, ValueTask<TResult>> callback,
        Func<TResult> unavailableResult, bool preserveDispatchFailure = false)
    {
        var retired = target.Reference.RetirementToken;
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, retired);
        var completed = false;
        try
        {
            invocation.Token.ThrowIfCancellationRequested();
            var result = await callback(target, invocation.Token).ConfigureAwait(false);
            completed = true;
            cancellationToken.ThrowIfCancellationRequested();
            await target.Reference.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            retired.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception error) when (AgentProviderAvailability.IsUnavailable(error, retired, cancellationToken)
            && (!preserveDispatchFailure || !completed && error is SunderRpcException
            {
                Error.DispatchState: SunderRpcDispatchState.NotDispatched,
                Error.RetrySafety: SunderRpcRetrySafety.Safe,
            }))
        {
            // Report unavailability only. Nothing here retries a command, file
            // mutation or stream. Post-call failures retain dispatch uncertainty.
            return unavailableResult();
        }
    }

    internal static AgentExecutionTargetContext Context(Guid? sessionId, string? profileId, AgentWorkspaceRecord workspace,
        AgentWorkspaceBindingRecord binding) => new()
    {
        SessionId = sessionId, ProfileId = profileId, Workspace = workspace, Binding = binding,
        AllowOutsideConfiguredScope = false, ApprovedResourceReferences = [], ApprovedResourceClaims = [],
        ApprovedResourceCapabilities = [], ResourceOperation = null, CapturePostMutationResource = false,
        ExpectedConfigurationGeneration = null,
    };
}
