using Sunder.Sdk.Packaging;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Contracts.Models;

/// <summary>A target-issued reservation for exactly one approved command. It is valid only on the issuing activation.</summary>
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record AgentCommandTicket(Guid TicketId, Guid SessionId, string WorkspaceId, string BindingId);

/// <summary>
/// One bounded output page. Offsets address UTF-16 code units in the original stream. A start past
/// the requested offset means earlier output was dropped. The final result preserves foreground shell semantics.
/// </summary>
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record AgentCommandPage(
    [property: SunderValueConstraints(Minimum = "0")] long StartOffset,
    [property: SunderValueConstraints(Minimum = "0")] long NextOffset,
    [property: SunderValueConstraints(Minimum = "0")] long EndOffset,
    string Text,
    [property: SunderValueConstraints(AllowedStrings = ["reserved", "running", "completed", "canceled", "failed"])] string State,
    AgentShellCommandResult? Result = null,
    string? Failure = null);
