namespace Sunder.Package.Agent.Contracts.Models;

// Private exchange between the Agent run owner and the first-party Shell tool.
// Only an execute context generated after permission checking can request a
// reservation. The reply is consumed before creating a transcript or model result.
[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record AgentShellCommandReservation(
    Guid CommandId, Guid TicketId, Guid SessionId, string WorkspaceId, string BindingId,
    Guid RunId, long RunRevision, string ToolCallId,
    string PackageId, string PackageVersion, string ProviderId, Guid ActivationId,
    long ActivationEpoch, long SessionGeneration, int ForegroundWaitSeconds)
{
    internal const string ShellPackage = "younics.ai.agent.tools.shell";
    internal const string ReserveAction = "shell.reserve-for-run.v1";
    internal const string Reserved = "shell-command-reserved-for-run";
}
