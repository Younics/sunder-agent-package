using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Tools.Files;

internal static class FileTargetResolution
{
    // Keep the same check at planning, mutation preflight and compensation.
    // In particular, Exists=false alone cannot authorize a create or confirm a delete.
    internal static async ValueTask<AgentResolvedResource> ResolveFileAsync(this FileExecutionTarget target,
        AgentExecutionTargetContext context, string path, CancellationToken cancellationToken)
        => RequireResolved(await target.Service.ResolveFileAsync(new() { Context = context, Path = path }, cancellationToken));

    internal static AgentResolvedResource RequireResolved(AgentResolvedResource resource)
    {
        if (resource.PermissionBoundaryId == AgentFileReadErrorCodes.PathCanonicalizationFailed)
            throw new FilePathResolutionException();
        return resource;
    }
}

internal sealed class FilePathResolutionException() : InvalidOperationException(
    "The file path could not be resolved safely. Check the workspace path, parent directories and symbolic links.");
