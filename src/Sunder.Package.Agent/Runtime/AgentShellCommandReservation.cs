using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Sdk.Rpc;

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

    // A missing provider or a transport failure leaves the ticket unresolved.
    // Only the original issuer can report that it no longer retains the ticket.
    internal static bool IsTicketUnavailable(SunderRpcException error)
        => error.Error is { Kind: SunderRpcErrorKind.Domain, Code: "agent.execution.command-unavailable" };

    // Keep the original v1 journal key. A changed payload for the same call
    // conflicts with that entry rather than creating a second command.
    internal static Guid IdFor(Guid sessionId, Guid runId, long runRevision, string toolCallId)
    {
        var key = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SessionId = sessionId, RunId = runId, RunRevision = runRevision, ToolCallId = toolCallId,
        });
        return new Guid(SHA256.HashData(key).AsSpan(0, 16));
    }
}
