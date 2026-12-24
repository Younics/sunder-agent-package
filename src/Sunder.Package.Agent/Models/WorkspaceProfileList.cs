using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Contracts.Models;

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record WorkspaceProfileList(bool CanCreate, IReadOnlyList<AgentProfileRecord> Profiles, string? Warning = null);

// The checkout cannot supply identity, credentials, grants, target bindings or
// internal flags. The owner editor can inspect a draft without activating it.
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
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal static class WorkspaceProfileId
{
    internal static bool IsScoped(string? id) => id?.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase) == true;
    internal static bool IsReview(string? id) => IsScoped(id) && id!.Count(c => c == ':') == 3;
    internal static string Canonical(string id) => IsReview(id) ? id[..id.LastIndexOf(':')] : id;
    internal static bool Allows(string? id, string? workspace) => !IsScoped(id)
        || !string.IsNullOrEmpty(workspace) && !IsReview(id) && id!.StartsWith($"workspace:{workspace}:", StringComparison.Ordinal);
}
