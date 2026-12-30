using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Sdk.Services;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Services;

[SunderService(SunderServiceExposure.Public, Key = "child-run-executor", ContractId = "younics.ai.agent.child.run.executor", ServiceId = "child-run-executor", IncludeSchemaDialect = true)]
[SunderServiceProvider(ProviderId = "agent.child.runs")]
[SunderAppUse(Actions = ["discover", "invoke"])]
public sealed partial class AgentChildRunExecutor(
    AgentUserMessageRunCoordinator userMessageRunCoordinator,
    AgentChildRunSessionService childRunSessionService,
    AgentActiveRunRegistry? activeRuns = null)
{
    [SunderMethod(TimeoutSeconds = 2100)]
    public ValueTask<AgentChildRunResult> RunChildAsync(AgentChildRunRequest request,
        SunderRpcInvocationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Only the Subagents owner can attest that this exact checkout file
        // was approved. Enforce this for inline calls as well as durable ones.
        if (WorkspaceProfileId.IsBound(request.ChildProfile.ProfileId)
            && (context.CallerPackageId != AgentDelegationProtocol.SubagentsPackage
                || !childRunSessionService.HasCurrentWorkspaceChild(request)))
            return Rejected("The workspace subagent is unavailable for this request.");
        if (request.AgentKind == AgentDelegationProtocol.ChildSteering)
        {
            if (context.CallerPackageId != AgentDelegationProtocol.SubagentsPackage)
                return Rejected("Only the owning task tool may submit child steering.");
            return ValueTask.FromResult(childRunSessionService.SteerChild(request));
        }
        if (AgentDelegationProtocol.TryReadSlot(request.AgentKind, out var slot, out var background))
        {
            if (context.CallerPackageId != AgentDelegationProtocol.SubagentsPackage)
                return Rejected("Only the owning task tool may reserve a child run.");
            // A synchronous RPC caller still owns its real deadline and all
            // nested calls. Only an Agent-owned parent may hand off dispatch.
            var parent = activeRuns?.GetCurrent(request.ParentSessionId, request.ParentRunId, request.ParentRunRevision);
            if (background && parent is not { IsCallerOwned: false })
                return Rejected("Background delegation needs an active Agent-owned parent.");
            if (parent?.IsCallerOwned == true)
                return RunInlineAsync(request with { AgentKind = "subagent" }, cancellationToken);
            try { return ValueTask.FromResult(childRunSessionService.AdmitChild(request, slot, background)); }
            catch (AgentUserTurnAdmissionException) { return Rejected("The delegation is no longer available for this request."); }
            catch (AgentUserTurnConflictException) { return Rejected("This delegation already belongs to a different request."); }
        }
        return RunInlineAsync(request, cancellationToken);

        static ValueTask<AgentChildRunResult> Rejected(string reason)
            => ValueTask.FromResult(new AgentChildRunResult(Guid.Empty, AgentRunStatus.Failed, reason));
    }

    internal async ValueTask<AgentChildRunResult> RunInlineAsync(AgentChildRunRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AgentChildRunSessionContext childRunSession;
        try { childRunSession = childRunSessionService.PrepareChildSession(request); }
        catch (AgentUserTurnAdmissionException)
        {
            return new(Guid.Empty, AgentRunStatus.Failed, "The parent session is unavailable for this request.");
        }
        var checkpoint = await userMessageRunCoordinator.RunInlineChildAsync(
            childRunSession.ChildSession,
            childRunSession.ChildProfile.ProfileId,
            request.UserMessage,
            request.WorkspaceId,
            cancellationToken);
        return childRunSessionService.BuildResult(childRunSession.ChildSession, checkpoint);
    }
}
