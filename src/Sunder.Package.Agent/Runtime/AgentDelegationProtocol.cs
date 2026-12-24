using System.Globalization;

namespace Sunder.Package.Agent.Contracts.Models;

// First-party extensions opt in through the loop descriptor. Older executors
// still receive ordinary synchronous requests and keep their session semantics.
[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class AgentDelegationProtocol
{
    internal const string DurableAdmission = "durable-child-admission.v1";
    internal const string BackgroundAdmission = "background-child-admission.v1";
    internal const string ChildSteering = "subagent.steer.v1";
    internal const string SteerRunArgument = "steer_run_id";
    internal const string BackgroundChild = "background-subagent";
    internal const string OwnerDefaultLoop = "agent-owned-default-loop.v1";
    internal const string SubagentsPackage = "younics.ai.agent.subagents";
    // Catalog lookup for the editor only. Execution always uses the parent session.
    internal const string SelectedWorkspace = "@selected";
    internal const int MaxBatchSize = 3;
    private const string AdmissionKindPrefix = "subagent.admission.v1/";
    private const string BackgroundKindPrefix = "subagent.background.v1/";

    internal static string AdmissionKind(int slot, bool background = false)
        => (background ? BackgroundKindPrefix : AdmissionKindPrefix) + slot.ToString(CultureInfo.InvariantCulture);

    internal static bool TryReadSlot(string? kind, out int slot, out bool background)
    {
        slot = -1;
        background = kind?.StartsWith(BackgroundKindPrefix, StringComparison.Ordinal) == true;
        var prefix = background ? BackgroundKindPrefix : AdmissionKindPrefix;
        return kind is not null && kind.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(kind.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out slot);
    }
}
