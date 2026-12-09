using System.Text.Json.Serialization;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Contracts.Models;

/// <summary>Queue creates a later turn. Steer addresses one specific revision at its next input boundary.</summary>
public enum AgentSubmissionMode
{
    [JsonStringEnumMemberName("queue")] Queue,
    [JsonStringEnumMemberName("steer")] Steer,
}

/// <summary>A text submission from a package authorized for the selected session, workspace and profile.</summary>
/// <remarks>Supply ExpectedRunRevision only for Steer. The authenticated RPC caller owns RequestId and its immutable payload.</remarks>
public sealed record AgentSubmissionRequest(Guid RequestId, Guid SessionId,
    [property: SunderValueConstraints(MinLength = 1, MaxLength = 256)] string WorkspaceId,
    [property: SunderValueConstraints(MinLength = 1, MaxLength = 256)] string ProfileId,
    [property: SunderValueConstraints(MinLength = 1, MaxLength = 65536)] string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] SunderRpcOptional<AgentSubmissionMode> Mode = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault), SunderValueConstraints(Minimum = "1")]
    SunderRpcOptional<long> ExpectedRunRevision = default);

/// <summary>The outcome of this submission. A delivered steer does not own the run receiving it.</summary>
public enum AgentSubmissionState
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("preparing")] Preparing,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("waiting-for-approval")] WaitingForApproval,
    [JsonStringEnumMemberName("waiting-for-children")] WaitingForChildren,
    [JsonStringEnumMemberName("delivered")] Delivered,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("interrupted")] Interrupted,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("retired")] Retired,
}

/// <summary>A caller-scoped receipt. Only an owned, completed queued turn can return response text.</summary>
public sealed record AgentSubmissionStatus(Guid RequestId, Guid SessionId, AgentSubmissionMode Mode,
    AgentSubmissionState State, Guid? RunId, long? RunRevision,
    [property: SunderValueConstraints(MaxLength = 8000)] string? ResponsePreview);
