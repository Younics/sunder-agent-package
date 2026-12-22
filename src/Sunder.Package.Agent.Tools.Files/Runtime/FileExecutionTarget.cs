using IExecutionTargetService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Execution_Target.IExecutionTargetService;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Files;

// The descriptor is the checked binding's policy snapshot; transport and retirement
// remain owned by the generated service reference.
internal sealed record FileExecutionTarget(ServiceReference<IExecutionTargetService> Reference, AgentExecutionTargetDescriptor Descriptor)
{
    internal IExecutionTargetService Service => Reference.Service;

    // Keep the same check at planning, mutation preflight and compensation.
    // In particular, Exists=false alone cannot authorize a create or confirm a delete.
    internal async ValueTask<AgentResolvedResource> ResolveFileAsync(
        AgentExecutionTargetContext context, string path, CancellationToken cancellationToken)
    {
        var resource = await Service.ResolveFileAsync(new() { Context = context, Path = path }, cancellationToken);
        if (resource.PermissionBoundaryId == AgentFileReadErrorCodes.PathCanonicalizationFailed)
            throw new FilePathResolutionException();
        return resource;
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

internal sealed class FilePathResolutionException() : InvalidOperationException(
    "The file path could not be resolved safely. Check the workspace path, parent directories and symbolic links.");
