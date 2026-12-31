using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Logging;

namespace Sunder.Package.Agent.Services.BehaviorLoops;

internal sealed class AgentToolCycleCoordinator(AgentLoopTerminalHandler terminalHandler)
{
    private readonly AgentLoopTerminalHandler _terminalHandler = terminalHandler;

    public async Task<AgentToolCycleResult> RunCycleAsync(
        IAgentBehaviorLoopRuntime host,
        AgentBehaviorLoopContext context,
        IReadOnlyList<FunctionCallContent> providerToolCalls,
        bool allowMultipleToolCalls,
        AgentRunProgressGuard progressGuard,
        AgentAssistantTurnState assistantTurnState,
        Stopwatch loopStopwatch,
        CancellationToken cancellationToken,
        AgentRunUsageTracker? usageTracker = null)
    {
        if (providerToolCalls.Count > 1 && !allowMultipleToolCalls)
        {
            var result = await _terminalHandler.FailAsync(
                host,
                assistantTurnState,
                "### Agent run failed\n\nThe provider requested multiple tool calls, but this profile/provider combination does not allow parallel tool calls.",
                "Provider requested multiple tool calls.",
                cancellationToken);
            return AgentToolCycleResult.Terminal(result);
        }

        if (usageTracker is not null)
            await usageTracker.ChargeToolCallsAsync(providerToolCalls.Count, cancellationToken).ConfigureAwait(false);
        var toolCalls = providerToolCalls.Select(CreateToolCallRequest).ToArray();
        var outcomes = await host.InvokeToolsAsync(toolCalls, assistantTurn: null, cancellationToken);
        var keyedOutcomes = outcomes
            .Take(toolCalls.Length)
            .Select((outcome, index) => new KeyValuePair<AgentToolCallRequest, AgentToolCallOutcome>(
                toolCalls[index],
                outcome));

        string? correction = null;
        var onlyRepeatedMedia = toolCalls.Length > 0;
        foreach (var keyedOutcome in keyedOutcomes)
        {
            var outcome = keyedOutcome.Value;
            if (outcome.Kind != AgentToolCallOutcomeKind.Executed)
            {
                var result = new AgentBehaviorLoopResult(
                    outcome.Checkpoint ?? context.RunningCheckpoint,
                    outcome.Kind == AgentToolCallOutcomeKind.WaitingForApproval
                        ? AgentBehaviorLoopCompletionKind.WaitingForApproval
                        : AgentBehaviorLoopCompletionKind.Failed);
                host.LogEvent(
                    PackageLogLevel.Information,
                    "behavior.loop.suspended",
                    result.CompletionKind.ToString(),
                    loopStopwatch.ElapsedMilliseconds);
                return AgentToolCycleResult.Terminal(result);
            }

            onlyRepeatedMedia &= progressGuard.RecordMediaRead(keyedOutcome.Key, outcome.Result);
            if (!progressGuard.RecordToolOutcome(keyedOutcome.Key, outcome, out var progressFailure))
            {
                continue;
            }
            if (progressFailure.IsCorrection)
            {
                correction = AgentRunProgressGuard.CorrectionInstruction;
                continue;
            }

            assistantTurnState.Turn = null;
            var progressResult = await _terminalHandler.InterruptAsync(
                host,
                assistantTurnState,
                progressFailure.VisibleMessage,
                progressFailure.CheckpointSummary,
                cancellationToken);
            host.LogEvent(
                PackageLogLevel.Warning,
                "behavior.loop.no_progress_detected",
                progressFailure.CheckpointSummary,
                loopStopwatch.ElapsedMilliseconds,
                progressFailure.Attributes);
            return AgentToolCycleResult.Terminal(progressResult);
        }

        if (outcomes.Count < toolCalls.Length)
        {
            assistantTurnState.Turn = null;
            var result = await _terminalHandler.FailAsync(
                host,
                assistantTurnState,
                "### Agent run failed\n\nOne or more requested tool calls did not produce an outcome.",
                "Tool invocation produced no outcome.",
                cancellationToken);
            return AgentToolCycleResult.Terminal(result);
        }

        if (onlyRepeatedMedia)
            correction = "These reads returned unchanged media. Use the attached results and your earlier observations. "
                + "Do not repeat this batch. If a file was omitted, request only that file when supported, or explain the limitation.";
        return AgentToolCycleResult.Continue(
            outcomes.Any(outcome => outcome.Result?.RequiresPromptContextRefresh == true), correction);
    }

    private static AgentToolCallRequest CreateToolCallRequest(FunctionCallContent functionCall)
        => new(
            string.IsNullOrWhiteSpace(functionCall.CallId)
                ? Guid.NewGuid().ToString("N")
                : functionCall.CallId,
            functionCall.Name,
            SerializeArguments(functionCall.Arguments));

    private static string SerializeArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var argument in arguments)
        {
            values[argument.Key] = argument.Value;
        }

        return JsonSerializer.Serialize(values);
    }
}

internal sealed record AgentToolCycleResult(
    bool ShouldContinue,
    AgentBehaviorLoopResult? TerminalResult,
    bool RequiresPromptContextRefresh = false,
    string? ContinuationInstruction = null)
{
    public static AgentToolCycleResult Continue(bool requiresPromptContextRefresh, string? continuationInstruction = null)
        => new(true, null, requiresPromptContextRefresh, continuationInstruction);

    public static AgentToolCycleResult Terminal(AgentBehaviorLoopResult result) => new(false, result);
}
