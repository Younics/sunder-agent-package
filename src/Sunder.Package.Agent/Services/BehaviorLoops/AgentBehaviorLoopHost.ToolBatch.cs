using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Services.BehaviorLoops;

internal sealed class AgentToolBatchCoordinator(AgentBehaviorLoopHost host)
{
    private readonly AgentBehaviorLoopHost _host = host;

    public async ValueTask<AgentToolCallOutcome> InvokeToolAsync(
        AgentToolCallRequest toolCall,
        AgentTurnRecord? assistantTurn,
        CancellationToken cancellationToken = default)
    {
        var outcomes = await InvokeToolsAsync([toolCall], assistantTurn, cancellationToken);
        if (outcomes.Count > 0)
        {
            return outcomes[0];
        }

        var failedCheckpoint = _host.SaveCheckpoint(
            AgentRunStatus.Failed,
            "Tool invocation produced no outcome.");
        return new AgentToolCallOutcome(AgentToolCallOutcomeKind.Failed, failedCheckpoint);
    }

    public async ValueTask<IReadOnlyList<AgentToolCallOutcome>> InvokeToolsAsync(
        IReadOnlyList<AgentToolCallRequest> toolCalls,
        AgentTurnRecord? assistantTurn,
        CancellationToken cancellationToken = default)
    {
        if (toolCalls.Count == 0)
        {
            return [];
        }

        var availableToolsById = await _host.GetAvailableToolsByIdAsync(cancellationToken);
        try
        {
            return await InvokePreparedBatchAsync(toolCalls, assistantTurn, availableToolsById, cancellationToken);
        }
        finally
        {
            await _host.ReleaseToolBatchStateAsync(toolCalls).ConfigureAwait(false);
        }
    }

    private async ValueTask<IReadOnlyList<AgentToolCallOutcome>> InvokePreparedBatchAsync(
        IReadOnlyList<AgentToolCallRequest> toolCalls, AgentTurnRecord? assistantTurn,
        IReadOnlyDictionary<string, AgentToolDescriptor> availableToolsById, CancellationToken cancellationToken)
    {
        await _host.PrepareToolExecutionsAsync(toolCalls, availableToolsById, cancellationToken);
        var outcomes = new AgentToolCallOutcome?[toolCalls.Count];
        var independentReads = toolCalls.All(call => availableToolsById.TryGetValue(call.ToolId, out var tool)
            && tool is { IsReadOnly: true, ConcurrencyMode: AgentToolConcurrencyMode.ParallelSafe });
        var nextToolCallIndex = 0;
        foreach (var batch in AgentBehaviorLoopHost.BuildToolExecutionBatches(toolCalls, availableToolsById))
        {
            var batchStartIndex = nextToolCallIndex;
            nextToolCallIndex += batch.Count;
            var ready = new List<AgentToolCallRequest>(batch.Count);
            var indices = new List<int>(batch.Count);
            for (var batchIndex = 0; batchIndex < batch.Count; batchIndex++)
            {
                var toolCall = batch[batchIndex];
                var permissionOutcome = await _host.EvaluateToolPermissionAsync(
                    toolCall,
                    assistantTurn,
                    availableToolsById,
                    cancellationToken);
                if (permissionOutcome is not null)
                {
                    outcomes[batchStartIndex + batchIndex] = permissionOutcome;
                    if (independentReads && permissionOutcome is { Kind: AgentToolCallOutcomeKind.Executed,
                        Result.ErrorCode: AgentFileReadErrorCodes.PathCanonicalizationFailed })
                        continue;
                    await PairUnexecutedCallsAsync(toolCalls, outcomes, batchStartIndex + batchIndex, permissionOutcome).ConfigureAwait(false);
                    if (ReferenceEquals(permissionOutcome, AgentBehaviorLoopHost.PendingQuestion))
                    {
                        // Pair every sibling before the UI can answer and advance the run epoch.
                        outcomes[batchStartIndex + batchIndex] = _host.WaitForQuestion(toolCall);
                    }
                    return outcomes.Select(outcome => outcome!).ToArray();
                }
                ready.Add(toolCall);
                indices.Add(batchStartIndex + batchIndex);
            }

            foreach (var toolCall in ready)
            {
                _host.RecordToolCallStart(toolCall);
            }

            var executedResults = await _host.ExecuteToolBatchAsync(
                ready,
                availableToolsById,
                cancellationToken);
            var recordingOrder = Enumerable.Range(0, executedResults.Count)
                .OrderBy(index => AgentBehaviorLoopHost.RequiresTerminalRecordingLast(executedResults[index]));
            var terminalOutcomeRecorded = false;
            foreach (var index in recordingOrder)
            {
                var outcome = await _host.RecordExecutedToolResultAsync(
                    executedResults[index],
                    cancellationToken);
                outcomes[indices[index]] = outcome;
                if (outcome.Kind != AgentToolCallOutcomeKind.Executed)
                {
                    terminalOutcomeRecorded = true;
                    break;
                }
            }

            if (terminalOutcomeRecorded)
            {
                for (var index = 0; index < toolCalls.Count; index++)
                {
                    if (outcomes[index] is null)
                    {
                        outcomes[index] = await _host.RecordUnexecutedToolCallAsync(
                            toolCalls[index],
                            "Tool result was not recorded because another call in the provider batch suspended the run.").ConfigureAwait(false);
                    }
                }

                return outcomes.Select(outcome => outcome!).ToArray();
            }
        }

        return outcomes.Select(outcome => outcome
            ?? throw new InvalidOperationException("Tool batch outcome was not populated.")).ToArray();
    }

    private async ValueTask PairUnexecutedCallsAsync(
        IReadOnlyList<AgentToolCallRequest> toolCalls,
        AgentToolCallOutcome?[] outcomes,
        int terminalIndex,
        AgentToolCallOutcome terminalOutcome)
    {
        for (var index = 0; index < toolCalls.Count; index++)
        {
            if (outcomes[index] is null && index != terminalIndex)
            {
                outcomes[index] = await _host.RecordUnexecutedToolCallAsync(
                    toolCalls[index],
                    terminalOutcome.Kind switch
                    {
                        _ when ReferenceEquals(terminalOutcome, AgentBehaviorLoopHost.PendingQuestion) => "Tool call was not executed because the agent asked a question.",
                        AgentToolCallOutcomeKind.WaitingForApproval => "Tool call was not executed because another call in the provider batch is waiting for permission.",
                        AgentToolCallOutcomeKind.Executed => "Tool call was not executed because another call in this provider batch returned corrective argument feedback. Review the recorded results before requesting further work; no call was automatically retried.",
                        _ => "Tool call was not executed because another call in the provider batch terminated the run.",
                    }).ConfigureAwait(false);
            }
        }
    }

}
