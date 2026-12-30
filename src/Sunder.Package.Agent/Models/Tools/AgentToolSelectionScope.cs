namespace Sunder.Package.Agent.Contracts.Models;

/// <summary>
/// Defines how a tool is assigned to an agent profile.
/// </summary>
public enum AgentToolSelectionScope
{
    /// <summary>The tool is selected individually by its tool and source identity.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("tool")] Tool = 0,

    /// <summary>The tool is enabled as part of its declared selection group.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("group")] Group = 1,
}
