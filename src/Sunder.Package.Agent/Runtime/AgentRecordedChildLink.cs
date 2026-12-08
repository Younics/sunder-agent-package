namespace Sunder.Package.Agent.Contracts.Models;

// Private presentation data in the on-demand detail of an interrupted task.
[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record AgentRecordedChildLink(
    Guid SessionId, long RunRevision, string Title, AgentRunStatus Status, string? Summary, bool ParentInterrupted,
    Guid? TurnId, Guid? ItemId, DateTimeOffset? TurnCreatedAtUtc);
