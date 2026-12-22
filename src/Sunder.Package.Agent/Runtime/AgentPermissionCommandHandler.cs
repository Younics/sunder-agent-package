using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;

namespace Sunder.Package.Agent.Runtime;

internal sealed class AgentPermissionCommandHandler(
    AgentPermissionService permissions,
    AgentRuntimeChangeHub changes)
{
    public async ValueTask<AgentPermissionProjection> HandleAsync(
        AgentPermissionCommand request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (request.Kind)
        {
            case AgentPermissionCommandKind.Read:
                break;
            case AgentPermissionCommandKind.SetUnrestricted:
                if (request.SessionId == Guid.Empty)
                    throw new AgentOwnerOperationException("An empty session id is invalid.");
                permissions.SetSessionUnrestrictedMode(request.SessionId ?? Guid.Empty,
                    request.IsEnabled ?? throw new AgentOwnerOperationException("Permission mode is required."));
                break;
            case AgentPermissionCommandKind.SaveOverride:
                permissions.SaveOverride(Require(request.ActionId), Require(request.BoundaryId),
                    request.Decision ?? throw new AgentOwnerOperationException("Permission decision is required."));
                break;
            case AgentPermissionCommandKind.DeleteOverride:
                permissions.DeleteOverride(Require(request.ActionId), Require(request.BoundaryId));
                break;
            default:
                throw new AgentOwnerOperationException("Unknown permission command.");
        }
        if (request.Kind != AgentPermissionCommandKind.Read)
        {
            changes.NotifyPermissionChanged(request.SessionId);
        }
        var sessionId = request.SessionId;
        var includeGlobalRules = sessionId is null;
        IReadOnlyList<AgentPermissionActionDescriptor> actions = includeGlobalRules
            ? await permissions.ListActionsAsync(cancellationToken).ConfigureAwait(false)
            : [];
        return new AgentPermissionProjection(
            changes.Revision,
            permissions.GetSessionState(sessionId ?? Guid.Empty),
            actions,
            includeGlobalRules ? permissions.ListOverrides() : [],
            sessionId is { } pendingId ? permissions.ListPendingRequestsForSessionTree(pendingId) : []);
    }

    private static string Require(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? throw new AgentOwnerOperationException("Permission identifier is required.")
            : value;
}
