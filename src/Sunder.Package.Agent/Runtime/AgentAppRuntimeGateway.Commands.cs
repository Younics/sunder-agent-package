using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Runtime;

internal sealed partial class AgentAppRuntimeGateway
{
    public async Task<AgentProfileRecord> CreateProfileAsync(
        string displayName,
        CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync(
                _owner.ExecuteProfileCommandAsync,
                new AgentProfileCommand(AgentProfileCommandKind.Create, DisplayName: displayName),
                cancellationToken)
            .ConfigureAwait(false);
        InvalidateDashboard();
        return result.Profile
               ?? throw new InvalidOperationException("Runtime did not return the created profile.");
    }

    public async Task SaveProfileAsync(
        string profileId, string displayName, string? description, string? instructions,
        string? chatProviderId, string? chatModelId, string? embeddingProviderId, string? embeddingModelId,
        IReadOnlyList<AgentProfileSelectableCapabilityAssignmentRecord>? selectableCapabilityAssignments = null,
        string? behaviorLoopId = null, string? behaviorLoopSourceId = null,
        string? behaviorLoopSettingsJson = null, string? chatModelSettingsJson = null,
        CancellationToken cancellationToken = default)
    {
        _ = await InvokeAsync(_owner.ExecuteProfileCommandAsync, new AgentProfileCommand(
                AgentProfileCommandKind.Save, profileId, displayName, description, instructions,
                chatProviderId, chatModelId, embeddingProviderId, embeddingModelId,
                selectableCapabilityAssignments, behaviorLoopId, behaviorLoopSourceId,
                behaviorLoopSettingsJson, chatModelSettingsJson), cancellationToken)
            .ConfigureAwait(false);
        InvalidateDashboard();
    }

    public async Task DeleteProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        _ = await InvokeAsync(
                _owner.ExecuteProfileCommandAsync,
                new AgentProfileCommand(AgentProfileCommandKind.Delete, ProfileId: profileId),
                cancellationToken)
            .ConfigureAwait(false);
        InvalidateDashboard();
    }

    public async Task<AgentWorkspaceRecord> CreateWorkspaceAsync(
        string displayName,
        CancellationToken cancellationToken = default)
    {
        var profileId = _selectionState is null ? null
            : await _selectionState.GetSelectedProfileIdAsync(cancellationToken).ConfigureAwait(false);
        var result = await InvokeAsync(
                _owner.ExecuteWorkspaceCommandAsync,
                new AgentWorkspaceCommand(AgentWorkspaceCommandKind.Create, DisplayName: displayName, SelectedProfileId: profileId),
                cancellationToken)
            .ConfigureAwait(false);
        InvalidateDashboard();
        InvalidateSessions();
        return result.Workspace
               ?? throw new InvalidOperationException("Runtime did not return the created workspace.");
    }

    public async Task SaveWorkspaceAggregateAsync(
        string workspaceId, string displayName, string? description,
        IReadOnlyList<AgentWorkspacePathRecord> paths,
        IReadOnlyList<AgentWorkspaceDocumentRecord> documents,
        string? executionTargetId,
        CancellationToken cancellationToken = default)
    {
        _ = await InvokeAsync(_owner.ExecuteWorkspaceCommandAsync, new AgentWorkspaceCommand(
                AgentWorkspaceCommandKind.Save, workspaceId, displayName, description, paths, documents,
                executionTargetId), cancellationToken)
            .ConfigureAwait(false);
        InvalidateDashboard();
    }

    public async Task DeleteWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        _ = await InvokeAsync(
                _owner.ExecuteWorkspaceCommandAsync,
                new AgentWorkspaceCommand(AgentWorkspaceCommandKind.Delete, WorkspaceId: workspaceId),
                cancellationToken)
            .ConfigureAwait(false);
        InvalidateDashboard();
        InvalidateSessions();
    }

    public async Task<AgentPermissionProjection> LoadGlobalPermissionsAsync(
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var generation = CaptureGlobalPermissionGeneration();
            var projection = await InvokeAsync(
                    _owner.ExecutePermissionCommandAsync,
                    new AgentPermissionCommand(AgentPermissionCommandKind.Read),
                    cancellationToken)
                .ConfigureAwait(false);
            if (TryCacheGlobalPermissions(projection, generation))
            {
                return projection;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    public async Task SetDefaultUnrestrictedModeAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var generation = CaptureGlobalPermissionGeneration();
        var projection = await InvokeAsync(_owner.ExecutePermissionCommandAsync,
            new AgentPermissionCommand(AgentPermissionCommandKind.SetUnrestricted, IsEnabled: enabled), cancellationToken)
            .ConfigureAwait(false);
        TryCacheGlobalPermissions(projection, generation);
    }

    public async Task SaveOverrideAsync(
        string actionId,
        string boundaryId,
        AgentPermissionDecision decision,
        CancellationToken cancellationToken = default)
    {
        var generation = CaptureGlobalPermissionGeneration();
        var projection = await InvokeAsync(_owner.ExecutePermissionCommandAsync, new AgentPermissionCommand(
                AgentPermissionCommandKind.SaveOverride,
                ActionId: actionId,
                BoundaryId: boundaryId,
                Decision: decision), cancellationToken)
            .ConfigureAwait(false);
        TryCacheGlobalPermissions(projection, generation);
    }

    public async Task DeleteOverrideAsync(
        string actionId,
        string boundaryId,
        CancellationToken cancellationToken = default)
    {
        var generation = CaptureGlobalPermissionGeneration();
        var projection = await InvokeAsync(_owner.ExecutePermissionCommandAsync, new AgentPermissionCommand(
                AgentPermissionCommandKind.DeleteOverride,
                ActionId: actionId,
                BoundaryId: boundaryId), cancellationToken)
            .ConfigureAwait(false);
        TryCacheGlobalPermissions(projection, generation);
    }
}
