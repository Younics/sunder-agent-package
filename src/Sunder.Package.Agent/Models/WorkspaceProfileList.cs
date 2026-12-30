using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Contracts.Models;

public sealed record WorkspaceProfileList(bool CanCreate, IReadOnlyList<AgentProfileRecord> Profiles, string? Warning = null);

// The checkout cannot supply identity, credentials, grants, target bindings or
// internal flags. Valid files are available to Chat and the editor alike.
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record WorkspaceAgentFile(string DisplayName, string? Description, string? Instructions,
    string? ChatProviderId, string? ChatModelId, string? ChatModelSettingsJson,
    string? EmbeddingProviderId, string? EmbeddingModelId,
    AgentProfileSelectableCapabilityAssignmentRecord[]? Capabilities,
    string? BehaviorLoopId, string? BehaviorLoopSourceId, string? BehaviorLoopSettingsJson)
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 8, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // A shared agent refers to a sibling subagent by filename. Only the
    // in-memory assignment includes this installation's workspace and root.
    internal const string Local = "workspace:";
    internal static bool IsLocalSubagent(AgentProfileSelectableCapabilityAssignmentRecord assignment)
        => string.Equals(assignment.Kind, AgentProfileSelectableCapabilityKinds.Subagent, StringComparison.OrdinalIgnoreCase)
            && string.Equals(assignment.SourceId, AgentDelegationProtocol.SubagentsPackage, StringComparison.OrdinalIgnoreCase)
            && WorkspaceProfileId.IsScoped(assignment.CapabilityId);

    internal AgentProfileSelectableCapabilityAssignmentRecord[] ResolveCapabilities(string profileId)
    {
        var scope = profileId[..(profileId.LastIndexOf('/') + 1)];
        return Capabilities?.Select(a => IsLocalSubagent(a)
            ? a with { CapabilityId = scope + a.CapabilityId[Local.Length..] } : a).ToArray() ?? [];
    }
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal static class WorkspaceProfileId
{
    internal const string SelectionKey = "agent.chat.selectedWorkspaceId";
    internal static bool IsScoped(string? id) => id?.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase) == true;
    // Keep sessions and assignments stable. Only editor mutations carry a
    // revision, so an older draft cannot overwrite an external file change.
    internal static bool HasRevision(string? id) => IsScoped(id) && id!.Count(c => c == ':') == 3;
    internal static string Canonical(string id) => HasRevision(id) ? id[..id.LastIndexOf(':')] : id;
    internal static string ForEdit(AgentProfileRecord profile) => IsScoped(profile.ProfileId)
        ? FormattableString.Invariant($"{profile.ProfileId}:{profile.UpdatedAtUtc.UtcTicks}") : profile.ProfileId;
    internal static bool IsChild(string? id) => id?.StartsWith("subagent-workspace:", StringComparison.OrdinalIgnoreCase) == true;
    internal static bool IsBound(string? id) => IsScoped(id) || IsChild(id);
    internal static bool Allows(string? id, string? workspace) => !IsBound(id)
        || !string.IsNullOrEmpty(workspace) && !HasRevision(id) && id!.StartsWith(
            IsChild(id) ? $"subagent-workspace:{workspace}:" : $"workspace:{workspace}:", StringComparison.Ordinal);
}
