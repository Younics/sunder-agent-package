using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Services.BehaviorLoops;
using Sunder.Sdk.Logging;

namespace Sunder.Package.Agent.Services;

internal sealed class AgentRunExecutionService(
    AgentSessionService sessionService,
    AgentWorkspaceService workspaceService,
    AgentMemoryCoordinator memoryCoordinator,
    AgentActiveRunRegistry activeRunRegistry,
    AgentRunEventLogger runEventLogger,
    AgentBehaviorLoopHostFactory behaviorLoopHostFactory,
    AgentBehaviorLoopResolver behaviorLoopResolver)
{
    private readonly AgentSessionService _sessionService = sessionService;
    private readonly AgentWorkspaceService _workspaceService = workspaceService;
    private readonly AgentMemoryCoordinator _memoryCoordinator = memoryCoordinator;
    private readonly AgentActiveRunRegistry _activeRunRegistry = activeRunRegistry;
    private readonly AgentRunEventLogger _runEventLogger = runEventLogger;
    private readonly AgentBehaviorLoopHostFactory _behaviorLoopHostFactory =
        behaviorLoopHostFactory;
    private readonly AgentBehaviorLoopResolver _behaviorLoopResolver = behaviorLoopResolver;

    internal async Task<AgentRunCheckpointRecord> ExecuteAsync(AgentRunStarted started)
    {
        var plan = started.Plan;
        AgentBehaviorLoopHost? host = null;
        try
        {
            var executionBinding = ResolveExecutionBinding(plan.Workspace);
            host = _behaviorLoopHostFactory.Create(
            plan.ProviderSelection,
                plan.Session,
                plan.Profile,
                plan.Workspace,
                plan.RunKey.RunId,
                plan.RunKey.RunRevision,
                plan.StartedAtUtc,
                plan.UserMessage,
                started.UserTurn.TurnId,
                executionBinding);
            var behaviorLoop = await _behaviorLoopResolver.ResolveAsync(plan.Profile, started.RunCancellationToken).ConfigureAwait(false);
            _runEventLogger.LogRunEvent(
                PackageLogLevel.Debug,
                plan.RunKey.SessionId,
                plan.RunKey.RunId,
                plan.RunKey.RunRevision,
                "behavior.loop.selected",
                "Behavior loop selected.",
                ElapsedMilliseconds(plan),
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["behavior.loop_id"] = behaviorLoop.Descriptor.LoopId,
                });
            var loopResult = await behaviorLoop.RunAsync(
                BuildContext(started, executionBinding),
                host,
                started.RunCancellationToken).ConfigureAwait(false);
            host.TryCompleteOpenAssistantTurn();
            loopResult = ResolveStoppedOrInterruptedRunResult(plan, loopResult);
            if (loopResult.CompletionKind == AgentBehaviorLoopCompletionKind.Interrupted)
                _runEventLogger.LogRunEvent(PackageLogLevel.Debug, plan.RunKey.SessionId, plan.RunKey.RunId,
                    plan.RunKey.RunRevision, "run.interruption.context", "Agent run interruption signals.", ElapsedMilliseconds(plan),
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["provider.retirement_requested"] = plan.ProviderSelection.IsRetiring,
                        ["run.cancellation_requested"] = started.RunCancellationToken.IsCancellationRequested,
                    });
            _runEventLogger.LogRunCompletion(
                plan.RunKey.SessionId,
                plan.RunKey.RunId,
                plan.RunKey.RunRevision,
                loopResult,
                ElapsedMilliseconds(plan));
            return loopResult.Checkpoint;
        }
        catch (OperationCanceledException)
        {
            host?.TryCompleteOpenAssistantTurn();
            var cancellationSummary = plan.ProviderSelection.IsRetiring
                ? $"Package '{plan.ProviderSelection.OwnerPackageId}' became unavailable during provider execution."
                : "Agent run was canceled after provider execution started.";
            _runEventLogger.LogRunEvent(
                PackageLogLevel.Warning,
                plan.RunKey.SessionId,
                plan.RunKey.RunId,
                plan.RunKey.RunRevision,
                "run.canceled",
                cancellationSummary,
                ElapsedMilliseconds(plan));
            return GetTerminalCheckpoint(plan)
                ?? _sessionService.TryTransitionRun(
                    plan.RunHandle.DurableLease!,
                    AgentRunStatus.Interrupted,
                    cancellationSummary)?.Checkpoint
                ?? GetTerminalCheckpoint(plan)
                ?? started.InterruptedCheckpoint
                ?? started.RunningCheckpoint;
        }
        catch (Exception ex)
        {
            return await HandleFailureAsync(started, ex).ConfigureAwait(false);
        }
    }

    private static AgentBehaviorLoopContext BuildContext(
        AgentRunStarted started,
        AgentWorkspaceBindingRecord? executionBinding)
    {
        var plan = started.Plan;
        return new AgentBehaviorLoopContext(
            plan.Session,
            plan.Profile,
            plan.ProviderSelection.Descriptor!.ProviderId,
            plan.ChatBinding.ModelId!,
            plan.RunCapabilities,
            plan.Workspace,
            executionBinding,
            plan.RunKey.RunId,
            plan.RunKey.RunRevision,
            started.RunningCheckpoint,
            plan.StartedAtUtc,
            plan.UserMessage,
            started.UserTurn.TurnId,
            plan.ModelVariant,
            plan.ModelSpeedOption,
            plan.ModelModeOption);
    }

    internal async Task<AgentRunCheckpointRecord> HandleFailureAsync(
        AgentRunStarted started,
        Exception exception)
    {
        var plan = started.Plan;
        if (!IsCurrent(plan))
        {
            return GetTerminalCheckpoint(plan)
                   ?? started.InterruptedCheckpoint
                   ?? started.RunningCheckpoint;
        }

        AgentTurnRecord assistantTurn;
        var delegating = AgentFailurePresentationPolicy.IsDeadline(exception)
            && _sessionService.Store.ListToolExecutions(plan.RunKey.SessionId).Any(tool =>
                tool.RunId == plan.RunKey.RunId && tool.Status == AgentToolExecutionStatus.Started
                && tool.OwnerPackageId == AgentDelegationProtocol.SubagentsPackage && tool.ToolId is "task" or "delegate_tasks");
        var presentation = AgentFailurePresentationPolicy.Create(exception, delegating);
        try
        {
            var openAssistantTurn = _sessionService.ListTurns(plan.RunKey.SessionId)
                .LastOrDefault(turn =>
                    turn.RunId == plan.RunKey.RunId
                    && turn.RunRevision == plan.RunKey.RunRevision
                    && turn.Role == AgentMessageRole.Assistant
                    && turn.Kind == AgentTurnKind.Message
                    && turn.IsStreaming);
            assistantTurn = openAssistantTurn is null
                ? _sessionService.AppendTextTurn(
                    plan.RunHandle.DurableLease!,
                    AgentMessageRole.Assistant,
                    presentation.Markdown)
                : _sessionService.UpdateTextTurn(
                    plan.RunHandle.DurableLease!,
                    openAssistantTurn.TurnId,
                    presentation.Markdown);
            assistantTurn = _sessionService.CompleteTextTurn(
                plan.RunHandle.DurableLease!,
                assistantTurn.TurnId);
        }
        catch (AgentRunTranscriptWriteRejectedException)
        {
            return GetTerminalCheckpoint(plan) ?? started.RunningCheckpoint;
        }
        var terminalCheckpoint = _sessionService.TryTransitionRun(
                                     plan.RunHandle.DurableLease!,
                                     presentation.Status,
                                     presentation.CheckpointSummary)?.Checkpoint
                                 ?? GetTerminalCheckpoint(plan)
                                 ?? started.RunningCheckpoint;
        _runEventLogger.LogRunEvent(
            presentation.IsInterrupted ? PackageLogLevel.Warning : PackageLogLevel.Error,
            plan.RunKey.SessionId,
            plan.RunKey.RunId,
            plan.RunKey.RunRevision,
            presentation.IsInterrupted ? "run.interrupted" : "run.failed",
            presentation.CheckpointSummary,
            ElapsedMilliseconds(plan),
            exception: exception);
        await _memoryCoordinator.PublishLifecycleEventAsync(
            presentation.LifecycleEventKind,
            plan.Session,
            plan.Profile,
            plan.RunKey.RunId,
            plan.RunKey.RunRevision,
            presentation.Status,
            plan.StartedAtUtc,
            plan.UserMessage,
            triggerTurn: assistantTurn,
            checkpoint: terminalCheckpoint,
            isInterrupted: presentation.IsInterrupted,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        return terminalCheckpoint;
    }

    private AgentBehaviorLoopResult ResolveStoppedOrInterruptedRunResult(
        AgentRunPlan plan,
        AgentBehaviorLoopResult loopResult)
    {
        if (loopResult.Checkpoint.Status == AgentRunStatus.Running
            && loopResult.CompletionKind == AgentBehaviorLoopCompletionKind.Interrupted)
        {
            var interrupted = GetTerminalCheckpoint(plan)
                ?? _sessionService.TryTransitionRun(
                    plan.RunHandle.DurableLease!,
                    AgentRunStatus.Interrupted,
                    "Agent run was canceled after provider execution started.")?.Checkpoint;
            if (interrupted is not null)
            {
                return new AgentBehaviorLoopResult(
                    interrupted,
                    AgentBehaviorLoopCompletionKind.Interrupted);
            }
        }

        if (loopResult.Checkpoint.Status != AgentRunStatus.Running || IsCurrent(plan))
        {
            return loopResult;
        }

        var replacement = GetTerminalCheckpoint(plan);
        return replacement is null
            ? loopResult
            : new AgentBehaviorLoopResult(replacement, ToCompletionKind(replacement.Status));
    }

    private AgentRunCheckpointRecord? GetTerminalCheckpoint(AgentRunPlan plan)
    {
        var latest = _sessionService.GetLatestCheckpoint(
            plan.RunKey.SessionId,
            plan.RunKey.RunRevision);
        return latest is not null
            && latest.RunRevision == plan.RunKey.RunRevision
            && latest.Status is AgentRunStatus.Completed
                or AgentRunStatus.Failed
                or AgentRunStatus.Stopped
                or AgentRunStatus.Interrupted
                ? latest
                : null;
    }

    private AgentWorkspaceBindingRecord? ResolveExecutionBinding(AgentWorkspaceRecord workspace) =>
        _workspaceService.ListBindings(workspace.WorkspaceId)
            .FirstOrDefault(binding =>
                binding.IsEnabled
                && string.Equals(
                    binding.Role,
                    AgentWorkspaceBindingRoles.PrimaryExecutionTarget,
                    StringComparison.OrdinalIgnoreCase));

    private bool IsCurrent(AgentRunPlan plan) =>
        _activeRunRegistry.IsCurrent(
            plan.RunKey.SessionId,
            plan.RunKey.RunId,
            plan.RunKey.RunRevision);

    private static AgentBehaviorLoopCompletionKind ToCompletionKind(AgentRunStatus status) =>
        status switch
        {
            AgentRunStatus.Completed => AgentBehaviorLoopCompletionKind.Completed,
            AgentRunStatus.WaitingForApproval => AgentBehaviorLoopCompletionKind.WaitingForApproval,
            AgentRunStatus.Stopped => AgentBehaviorLoopCompletionKind.Stopped,
            AgentRunStatus.Interrupted => AgentBehaviorLoopCompletionKind.Interrupted,
            _ => AgentBehaviorLoopCompletionKind.Failed,
        };

    private static long ElapsedMilliseconds(AgentRunPlan plan) =>
        Math.Max(0, (long)(DateTimeOffset.UtcNow - plan.StartedAtUtc).TotalMilliseconds);
}
