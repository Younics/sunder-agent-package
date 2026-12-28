using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Subagents.Models;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
public sealed record SubagentRecord(
    string SubagentId,
    string DisplayName,
    string? Description,
    string? Instructions,
    string? ChatProviderId,
    string? ChatModelId,
    IReadOnlyList<AgentProfileSelectableCapabilityAssignmentRecord>? SelectableCapabilityAssignments,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? ChatModelSettingsJson = null)
{
    public string? WorkspaceDigest { get; init; }
    public string? ReviewText { get; init; }
    internal static bool IsScoped(string? id) => id?.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase) == true;

    public bool HasRequiredDescription => !string.IsNullOrWhiteSpace(Description);

    public string DescriptionDisplay => ReviewText is not null ? "Review required" : HasRequiredDescription
        ? Description!.Trim()
        : "Incomplete: description required before this subagent can be used.";
}
