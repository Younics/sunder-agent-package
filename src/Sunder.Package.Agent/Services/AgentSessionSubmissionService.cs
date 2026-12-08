using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Storage;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Services;

[SunderService(SunderServiceExposure.Public, Key = "session-submissions", ContractId = "younics.ai.agent.session.submissions",
    ServiceId = "session-submissions", IncludeSchemaDialect = true)]
[SunderServiceProvider(ProviderId = "agent.session.submissions")]
[SunderServiceError(Denied, Description = "The calling package does not have submission access.")]
[SunderServiceError(Invalid, Description = "The input cannot be accepted in the requested scope or state.")]
[SunderServiceError(Conflict, Description = "The caller already used this request ID with a different payload.")]
[SunderAppUse(Enabled = false)]
public sealed partial class AgentSessionSubmissionService(AgentSessionService sessions, AgentRunCoordinator runs,
    AgentRunStopCoordinator stop, AgentSessionTransitionGate gate, AgentSessionDeletionFence deletionFence)
{
    private const string Denied = "agent.submissions.access-denied";
    private const string Invalid = "agent.submissions.invalid-input";
    private const string Conflict = "agent.submissions.request-conflict";

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = [Denied, Invalid, Conflict])]
    public async ValueTask<AgentSubmissionStatus> SubmitAsync(AgentSubmissionRequest request, SunderRpcInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        var caller = GetCaller(context);
        var mode = request.Mode.TryGetValue(out var specifiedMode) ? specifiedMode : AgentSubmissionMode.Queue;
        var targetsRevision = request.ExpectedRunRevision.TryGetValue(out var revision);
        if (!Enum.IsDefined(mode) || request.WorkspaceId is not { Length: > 0 and <= 256 }
            || request.ProfileId is not { Length: > 0 and <= 256 } || targetsRevision && revision <= 0
            || (mode == AgentSubmissionMode.Steer) != targetsRevision)
            throw new SunderRpcException(new(SunderRpcErrorKind.Domain, Invalid,
                "Specify a workspace and profile. Only Steer takes a positive target run revision."));
        using var admission = await gate.EnterAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        try
        {
            if (sessions.GetSession(request.SessionId) is { } session && deletionFence.IsFenced(session))
                throw new AgentSubmissionAccessException();
            sessions.Store.SubmitSessionInput(caller, request.RequestId, request.SessionId, request.ProfileId, request.WorkspaceId,
                mode == AgentSubmissionMode.Queue ? AgentInputMode.Queue : AgentInputMode.Steer, revision, request.Message);
        }
        catch (AgentSubmissionAccessException exception) { throw new SunderRpcException(new(SunderRpcErrorKind.Domain, Denied, exception.Message)); }
        catch (AgentUserTurnConflictException) { throw new SunderRpcException(new(SunderRpcErrorKind.Domain, Conflict, "This request ID belongs to a different submission.")); }
        catch (AgentUserTurnAdmissionException exception) { throw new SunderRpcException(new(SunderRpcErrorKind.Domain, Invalid, exception.Message)); }
        sessions.PublishCommittedSessionChanged(request.SessionId);
        runs.SignalDispatcher();
        return sessions.Store.GetPackageSubmissionStatus(caller, request.RequestId)!;
    }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = [Denied])]
    public ValueTask<AgentSubmissionStatus?> GetStatusAsync(Guid requestId, SunderRpcInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(sessions.Store.GetPackageSubmissionStatus(GetCaller(context), requestId));
    }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = [Denied])]
    public ValueTask<AgentSubmissionStatus?> CancelAsync(Guid requestId, SunderRpcInvocationContext context,
        CancellationToken cancellationToken = default)
        => stop.CancelPackageSubmissionAsync(GetCaller(context), requestId, cancellationToken);

    private static string GetCaller(SunderRpcInvocationContext context)
        => AgentLocalStore.IsSubmissionPackageId(context.CallerPackageId) ? context.CallerPackageId!
            : throw new SunderRpcException(new(SunderRpcErrorKind.Domain, Denied, "An authenticated package caller is required."));
}
