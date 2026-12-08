namespace Sunder.Package.Agent.Subagents.Services;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
public static class SubagentConstants
{
    public const string PackageId = "younics.ai.agent.subagents";

    public const string SubsessionsViewId = "younics.ai.agent.subagents.sessions";

    public const string SubsessionNavigationSessionIdKey = "sessionId";

    public const string OrchestratedBehaviorLoopId = "orchestrated";

    public const string FeatureKind = "subagents";

    public const string TaskToolId = "task";

    public const string DelegateTasksToolId = "delegate_tasks";

    internal const int MaxBatchDelegationCount = Sunder.Package.Agent.Contracts.Models.AgentDelegationProtocol.MaxBatchSize;
}
