using System.Globalization;

namespace Sunder.Package.Agent.Contracts.Models;

// First-party extensions opt in through the loop descriptor. Older executors
// still receive ordinary synchronous requests and keep their session semantics.
[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class AgentDelegationProtocol
{
    internal const string DurableAdmission = "durable-child-admission.v1";
    internal const string OwnerDefaultLoop = "agent-owned-default-loop.v1";
    internal const string SubagentsPackage = "younics.ai.agent.subagents";
    internal const int MaxBatchSize = 3;
    private const string AdmissionKindPrefix = "subagent.admission.v1/";

    internal static string AdmissionKind(int slot) => AdmissionKindPrefix + slot.ToString(CultureInfo.InvariantCulture);

    internal static bool TryReadSlot(string? kind, out int slot)
    {
        slot = -1;
        return kind is not null && kind.StartsWith(AdmissionKindPrefix, StringComparison.Ordinal)
            && int.TryParse(kind.AsSpan(AdmissionKindPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out slot);
    }
}
