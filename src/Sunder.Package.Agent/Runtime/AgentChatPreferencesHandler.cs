using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Runtime;

internal sealed class AgentChatPreferencesHandler(
    IPackageContext context, AgentLocalStore store, AgentRuntimeChangeHub changes)
{
    private readonly AgentChatPreferencesStore _preferences = new(
        context.Storage.State, changes.InstanceId, changes.NotifyChatPreferencesChanged,
        selection => WorkspaceProfileId.Allows(selection.ProfileId, selection.WorkspaceId)
            && (selection.ProfileId is null || store.GetProfile(selection.ProfileId) is not null)
            && (selection.WorkspaceId is null || store.GetWorkspace(selection.WorkspaceId) is not null)
            && (selection.SessionId is null || selection.WorkspaceId is not null
                && store.GetSession(selection.SessionId.Value) is { ParentSessionId: null } session
                && session.WorkspaceId == selection.WorkspaceId),
        changes.NotifyWorkspaceSelectionChanged);

    internal ValueTask<AgentChatPreferences> ReadAsync(AgentChatPreferencesRequest request, CancellationToken token)
        => _preferences.ReadAsync(request, token);

    internal ValueTask<AgentChatPreferences> UpdateAsync(AgentChatPreferencesUpdate request, CancellationToken token)
        => _preferences.UpdateAsync(request, token);
}
