using System.Diagnostics;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Sdk.Logging;

namespace Sunder.Package.Agent.Services.BehaviorLoops;

internal sealed partial class AgentBehaviorLoopHost
{
    public async ValueTask<IReadOnlyList<AgentRuntimeTool>> ListReadyToolsAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        LogEvent(PackageLogLevel.Debug, "tools.ready_list.start", "Listing ready tools.");
        try
        {
            var ownedTools = await _toolService.ListReadyOwnedRuntimeToolsAsync(
                _profile,
                _session.SessionId,
                _workspace,
                cancellationToken);
            if (_session.AgentKind == AgentDelegationProtocol.BackgroundChild)
                ownedTools = ownedTools.Where(tool => tool.RuntimeTool.Descriptor.IsReadOnly).ToArray();

            // An inline child belongs to its RPC caller. A human answer cannot
            // transfer that caller's work to the background dispatcher.
            if (isCallerOwned)
            {
                ownedTools = ownedTools.Where(tool => tool.OwnerPackageId != AgentQuestionToolSource.Owner
                    || tool.RuntimeTool.Descriptor.SourceId != AgentQuestionToolSource.SourceId).ToArray();
            }
            _availableOwnedToolsById = ownedTools
                .ToDictionary(tool => tool.RuntimeTool.Descriptor.ToolId, StringComparer.OrdinalIgnoreCase);
            _availableToolsById = ownedTools
                .Select(tool => tool.RuntimeTool.Descriptor)
                .ToDictionary(tool => tool.ToolId, StringComparer.OrdinalIgnoreCase);
            LogEvent(
                PackageLogLevel.Debug,
                "tools.ready_list.completed",
                $"{ownedTools.Count} ready tool(s)",
                stopwatch.ElapsedMilliseconds,
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["tool.count"] = ownedTools.Count,
                });
            return ownedTools.Select(static tool => tool.RuntimeTool).ToArray();
        }
        catch (OperationCanceledException)
        {
            LogEvent(PackageLogLevel.Debug, "tools.ready_list.canceled", "Ready tool listing was canceled.", elapsedMilliseconds: stopwatch.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            LogEvent(PackageLogLevel.Warning, "tools.ready_list.failed", "Ready tool listing failed.", stopwatch.ElapsedMilliseconds, exception: ex);
            throw;
        }
    }

    internal void RecordToolCallStart(AgentToolCallRequest toolCall)
    {
        SaveCheckpoint(AgentRunStatus.Running, $"Executing tool '{toolCall.ToolId}'.");
        ReportRunActivity(AgentRunActivityKind.Tool, "Running tools");

        LogEvent(PackageLogLevel.Information, "tool.execution.start", "Executing tool.", attributes: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tool.id"] = toolCall.ToolId,
        });
    }

    private async Task<AgentToolCallOutcome> RecordSecurityDenialAsync(
        AgentToolCallRequest toolCall,
        string summary,
        string errorCode,
        CancellationToken cancellationToken)
    {
        var result = new AgentToolResult(
            toolCall.ToolId,
            summary,
            Content: $"### Tool denied\n\n{summary}",
            IsError: true,
            ErrorCode: errorCode);
        await _toolService.ReleasePreparedInvocationAsync(GetToolExecution(toolCall.CallId).ExecutionId).ConfigureAwait(false);
        var resultTurn = CompleteToolExecution(
            toolCall,
            result,
            AgentToolExecutionStatus.Failed,
            errorCode);
        var checkpoint = SaveCheckpoint(AgentRunStatus.Failed, summary);
        await PublishLifecycleEventAsync(
            AgentLifecycleEventKind.RunFailed,
            AgentRunStatus.Failed,
            triggerTurn: resultTurn,
            checkpoint: checkpoint,
            cancellationToken: cancellationToken);
        return new AgentToolCallOutcome(AgentToolCallOutcomeKind.Denied, checkpoint, result);
    }

    private async Task<AgentToolCallOutcome> RecordApprovedSecurityDenialAsync(
        AgentPendingPermissionRequestRecord pending,
        string summary,
        string errorCode,
        CancellationToken cancellationToken)
    {
        var result = new AgentToolResult(
            pending.ToolId ?? string.Empty,
            summary,
            Content: $"### Approved tool not executed\n\n{summary}",
            IsError: true,
            ErrorCode: errorCode);
        if (pending.ToolExecutionId is { } executionId)
        {
            await _toolService.ReleasePreparedInvocationAsync(executionId).ConfigureAwait(false);
        }
        var resultTurn = CompleteToolExecution(
            pending,
            result,
            AgentToolExecutionStatus.Failed,
            errorCode,
            AgentPendingPermissionStatus.Expired);
        var checkpoint = SaveCheckpoint(AgentRunStatus.Failed, summary);
        await PublishLifecycleEventAsync(
            AgentLifecycleEventKind.RunFailed,
            AgentRunStatus.Failed,
            triggerTurn: resultTurn,
            checkpoint: checkpoint,
            cancellationToken: cancellationToken);
        return new AgentToolCallOutcome(AgentToolCallOutcomeKind.Denied, checkpoint, result);
    }

    internal async Task<IReadOnlyList<ExecutedToolResult>> ExecuteToolBatchAsync(
        IReadOnlyList<AgentToolCallRequest> batch,
        IReadOnlyDictionary<string, AgentToolDescriptor> availableToolsById,
        CancellationToken cancellationToken)
    {
        var inFlight = new Dictionary<string, Task<ResolvedToolResult>>(StringComparer.Ordinal);
        var tasks = batch.Select(call => ExecuteToolCallForBatchAsync(
            call,
            availableToolsById,
            inFlight,
            cancellationToken));
        return await Task.WhenAll(tasks);
    }

    private async Task<ExecutedToolResult> ExecuteToolCallForBatchAsync(
        AgentToolCallRequest toolCall,
        IReadOnlyDictionary<string, AgentToolDescriptor> availableToolsById,
        IDictionary<string, Task<ResolvedToolResult>> inFlight,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var resolved = await ResolveBatchToolResultAsync(toolCall, availableToolsById, inFlight, cancellationToken);
        return new ExecutedToolResult(
            toolCall,
            resolved.Result,
            stopwatch.ElapsedMilliseconds,
            resolved.WasReadOnlyCacheHit);
    }

    private async Task<ResolvedToolResult> ResolveBatchToolResultAsync(
        AgentToolCallRequest toolCall,
        IReadOnlyDictionary<string, AgentToolDescriptor> availableToolsById,
        IDictionary<string, Task<ResolvedToolResult>> inFlight,
        CancellationToken cancellationToken)
    {
        if (!IsCacheableReadOnlyTool(toolCall.ToolId, availableToolsById)
            || HasTransientResourceCapabilities(toolCall.CallId))
        {
            return await ResolveToolResultAsync(toolCall, availableToolsById, cancellationToken);
        }

        var key = BuildToolCallCacheKey(toolCall);
        if (!inFlight.TryGetValue(key, out var primaryTask))
        {
            primaryTask = ResolveToolResultAsync(toolCall, availableToolsById, cancellationToken);
            inFlight[key] = primaryTask;
            return await primaryTask;
        }

        var primary = await primaryTask;
        // Never replay another call's media reference. Dispatch the independently
        // authorized request and let storage share only the verified bytes.
        return primary.Result.IsError || AgentToolService.HasCallBoundMedia(primary.Result)
            ? await ResolveToolResultAsync(toolCall, availableToolsById, cancellationToken)
            : new ResolvedToolResult(
                CreateDuplicateReadOnlyToolResult(toolCall.ToolId, primary.Result),
                WasReadOnlyCacheHit: true);
    }

    internal async Task<AgentToolCallOutcome> RecordExecutedToolResultAsync(
        ExecutedToolResult executed,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentRun())
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var call = executed.ToolCall;
        var result = executed.Result;
        // Cache hits and same-batch deduplication bypass ExecuteToolAsync's
        // finally block, but still own a prepared reference of their own.
        await _toolService.ReleasePreparedInvocationAsync(GetToolExecution(call.CallId).ExecutionId).ConfigureAwait(false);
        if (AgentToolSuspensionCompatibility.TryCreateChildJoin(call, result, _userTurnId, out var childJoin))
        {
            var suspended = _sessionService.SuspendRunAndCompleteToolExecution(
                _runLease,
                childJoin!,
                result.Summary,
                GetToolExecution(call.CallId).ExecutionId,
                result,
                "child-suspension-durable");
            return new AgentToolCallOutcome(AgentToolCallOutcomeKind.WaitingForApproval, suspended.Checkpoint, result);
        }

        if (AgentToolSuspensionCompatibility.IsChildWait(result.ErrorCode))
        {
            CompleteToolExecution(
                call,
                result,
                AgentToolExecutionStatus.Failed,
                AgentToolResultErrorCodes.ChildWaitingForApproval);
            var checkpoint = SaveCheckpoint(AgentRunStatus.Failed, "A waiting child task did not provide a durable child-session identity.");
            return new AgentToolCallOutcome(AgentToolCallOutcomeKind.Failed, checkpoint, result);
        }

        var executionStatus = string.Equals(
            result.ErrorCode,
            AgentToolResultErrorCodes.ToolOutcomeAmbiguous,
            StringComparison.Ordinal)
            ? AgentToolExecutionStatus.Ambiguous
            : result.IsError
                ? AgentToolExecutionStatus.Failed
                : AgentToolExecutionStatus.Completed;
        LogEvent(
            executionStatus == AgentToolExecutionStatus.Ambiguous
                ? PackageLogLevel.Warning
                : result.IsError ? PackageLogLevel.Error : PackageLogLevel.Information,
            executionStatus == AgentToolExecutionStatus.Ambiguous
                ? "tool.execution.ambiguous"
                : result.IsError ? "tool.execution.failed" : "tool.execution.completed",
            result.Summary,
            executed.ElapsedMilliseconds,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tool.id"] = call.ToolId,
                ["tool.backend_id"] = result.BackendId,
                ["tool.was_truncated"] = result.WasTruncated,
                ["tool.is_error"] = result.IsError,
                ["tool.error_code"] = result.ErrorCode,
                ["tool.content_length"] = result.Content?.Length ?? 0,
            });
        var resultTurn = CompleteToolExecution(
            call,
            result,
            executionStatus,
            executed.WasReadOnlyCacheHit
                ? "read-only-cache-hit"
                : result.ErrorCode ?? (result.IsError ? "tool-failed" : "tool-completed"),
            executed.WasReadOnlyCacheHit);
        await PublishLifecycleEventAsync(
            AgentLifecycleEventKind.ToolResultRecorded,
            AgentRunStatus.Running,
            triggerTurn: resultTurn,
            cancellationToken: cancellationToken);
        SaveCheckpoint(
            AgentRunStatus.Running,
            executionStatus switch
            {
                AgentToolExecutionStatus.Ambiguous => $"Tool '{call.ToolId}' returned without a definitive outcome. Continuing provider execution.",
                AgentToolExecutionStatus.Failed => $"Tool '{call.ToolId}' returned an error result. Continuing provider execution.",
                _ => $"Tool '{call.ToolId}' completed. Continuing provider execution.",
            });
        return new AgentToolCallOutcome(AgentToolCallOutcomeKind.Executed, Result: result);
    }

    internal static bool RequiresTerminalRecordingLast(ExecutedToolResult executed)
        => AgentToolSuspensionCompatibility.IsChildWait(executed.Result.ErrorCode);

    internal static IReadOnlyList<IReadOnlyList<AgentToolCallRequest>> BuildToolExecutionBatches(
        IReadOnlyList<AgentToolCallRequest> calls,
        IReadOnlyDictionary<string, AgentToolDescriptor> availableToolsById)
    {
        var batches = new List<IReadOnlyList<AgentToolCallRequest>>();
        var parallel = new List<AgentToolCallRequest>();
        foreach (var call in calls)
        {
            var isParallelSafe = availableToolsById.TryGetValue(call.ToolId, out var descriptor)
                                 && descriptor.ConcurrencyMode == AgentToolConcurrencyMode.ParallelSafe;
            if (isParallelSafe)
            {
                parallel.Add(call);
                if (parallel.Count >= MaxParallelToolExecutions)
                {
                    batches.Add(parallel.ToArray());
                    parallel.Clear();
                }
                continue;
            }

            if (parallel.Count > 0)
            {
                batches.Add(parallel.ToArray());
                parallel.Clear();
            }
            batches.Add([call]);
        }

        if (parallel.Count > 0)
        {
            batches.Add(parallel.ToArray());
        }
        return batches;
    }

    private async Task<ResolvedToolResult> ResolveToolResultAsync(
        AgentToolCallRequest call,
        IReadOnlyDictionary<string, AgentToolDescriptor> availableToolsById,
        CancellationToken cancellationToken)
    {
        if (!_toolService.IsCurrentWorkspaceExecutionContext(_workspace, _executionBinding))
        {
            return new ResolvedToolResult(
                new AgentToolResult(
                    call.ToolId,
                    "The workspace execution context changed before the tool could run.",
                    Content: "### Tool not dispatched\n\nThe workspace paths or execution binding changed. Retry the tool against the current workspace configuration.",
                    IsError: true,
                    ErrorCode: AgentToolSecurityErrorCodes.PermissionContextChanged),
                WasReadOnlyCacheHit: false);
        }
        if (!IsCacheableReadOnlyTool(call.ToolId, availableToolsById)
            || HasTransientResourceCapabilities(call.CallId)
            || _executionTargetConfigurationGenerationByCallId.GetValueOrDefault(call.CallId) is not null)
        {
            try
            {
                return new ResolvedToolResult(
                    await ExecuteToolAsync(call, availableToolsById[call.ToolId], cancellationToken),
                    WasReadOnlyCacheHit: false);
            }
            finally
            {
                InvalidateReadOnlyToolResultCache();
            }
        }

        var key = BuildToolCallCacheKey(call);
        lock (_readOnlyToolResultCacheSync)
        {
            if (_readOnlyToolResultCache.TryGetValue(key, out var cached))
            {
                return new ResolvedToolResult(
                    CreateDuplicateReadOnlyToolResult(call.ToolId, cached),
                    WasReadOnlyCacheHit: true);
            }
        }

        var executed = await ExecuteToolAsync(call, availableToolsById[call.ToolId], cancellationToken);
        if (!executed.IsError && !executed.RequiresPromptContextRefresh && !AgentToolService.HasCallBoundMedia(executed)
            && !AgentToolSuspensionCompatibility.IsChildWait(executed.ErrorCode))
        {
            lock (_readOnlyToolResultCacheSync)
            {
                if (_readOnlyToolResultCache.Count >= 64)
                    _readOnlyToolResultCache.Clear();
                _readOnlyToolResultCache[key] = executed;
            }
        }
        return new ResolvedToolResult(executed, WasReadOnlyCacheHit: false);
    }

    private async Task<AgentToolResult> ExecuteToolAsync(
        AgentToolCallRequest call,
        AgentToolDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var allowOutsideConfiguredScope = _allowOutsideConfiguredScopeByCallId.GetValueOrDefault(call.CallId);
        var approvedResourceReferences = _approvedResourceReferencesByCallId.GetValueOrDefault(call.CallId) ?? [];
        var approvedResourceClaims = _approvedResourceClaimsByCallId.GetValueOrDefault(call.CallId) ?? [];
        var approvedResourceCapabilities = _approvedResourceCapabilitiesByCallId.GetValueOrDefault(call.CallId) ?? [];
        var executionTargetConfigurationGeneration =
            _executionTargetConfigurationGenerationByCallId.GetValueOrDefault(call.CallId);
        var execution = GetToolExecution(call.CallId);
        var invocation = _toolService.GetPreparedInvocation(execution.ExecutionId)
            ?? throw new InvalidOperationException(
                $"Tool '{call.ToolId}' no longer has its prepared package invocation reference.");
        var preflight = await _toolService.PreflightExecutionAsync(
            call.ToolId,
            call.ArgumentsJson,
            _session.SessionId,
            _profile.ProfileId,
            _workspace,
            allowOutsideConfiguredScope,
            _runId,
            _runRevision,
            _userTurnId,
            call.CallId,
            approvedResourceReferences: approvedResourceReferences,
            approvedResourceClaims: approvedResourceClaims,
            approvedResourceCapabilities: approvedResourceCapabilities,
            cancellationToken: cancellationToken,
            advertisedDescriptor: descriptor,
            advertisedOwnerPackageId: execution.OwnerPackageId,
            advertisedInvocation: invocation,
            expectedExecutionBinding: _executionBinding,
            expectedExecutionTargetConfigurationGeneration: executionTargetConfigurationGeneration,
            enforceExpectedExecutionContext: true);
        if (preflight is not null)
        {
            await _toolService.ReleasePreparedInvocationAsync(execution.ExecutionId).ConfigureAwait(false);
            return preflight;
        }

        var recordDispatchStarted = CreateDispatchStartedCallback(execution);
        var executionTask = _toolService.ExecuteAsync(
            call.ToolId,
            call.ArgumentsJson,
            _session.SessionId,
            _profile.ProfileId,
            _workspace,
            allowOutsideConfiguredScope,
            runId: _runId,
            runRevision: _runRevision,
            userTurnId: _userTurnId,
            toolCallId: call.CallId,
            approvedResourceReferences: approvedResourceReferences,
            approvedResourceClaims: approvedResourceClaims,
            approvedResourceCapabilities: approvedResourceCapabilities,
            advertisedDescriptor: descriptor,
            advertisedOwnerPackageId: execution.OwnerPackageId,
            advertisedInvocation: invocation,
            expectedExecutionBinding: _executionBinding,
            expectedExecutionTargetConfigurationGeneration: executionTargetConfigurationGeneration,
            enforceExpectedExecutionContext: true,
            dispatchStarted: recordDispatchStarted,
            cancellationToken: cancellationToken);
        try
        {
            return await executionTask;
        }
        finally
        {
            await _toolService.ReleasePreparedInvocationAsync(execution.ExecutionId).ConfigureAwait(false);
        }
    }

    private Action CreateDispatchStartedCallback(AgentToolExecutionRecord execution)
    {
        var dispatchRecorded = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref dispatchRecorded, 1) != 0)
            {
                return;
            }

            var started = _sessionService.StartToolExecution(
                _runLease,
                execution.ExecutionId,
                execution.InvocationFingerprint);
            _sessionService.PublishToolExecutionStarted(_runLease, started.ToolCallTurn);
        };
    }

    private async Task<AgentToolResult> ExecuteApprovedToolAsync(
        AgentPendingPermissionRequestRecord pending,
        AgentToolDescriptor advertisedDescriptor,
        string advertisedOwnerPackageId,
        AgentToolInvocationReference advertisedInvocation,
        IReadOnlyList<string> approvedResourceReferences,
        IReadOnlyList<AgentResourceClaim> approvedResourceClaims,
        IReadOnlyList<string> approvedResourceCapabilities,
        Action dispatchStarted,
        CancellationToken cancellationToken)
    {
        var allowOutsideConfiguredScope = string.Equals(
            pending.BoundaryId,
            AgentPermissionBoundaryIds.OutsideConfiguredScope,
            StringComparison.OrdinalIgnoreCase);
        try
        {
            return await _toolService.ExecuteAsync(
                pending.ToolId ?? string.Empty,
                pending.ArgumentsJson,
                pending.SessionId,
                _profile.ProfileId,
                _workspace,
                allowOutsideConfiguredScope: allowOutsideConfiguredScope,
                runId: pending.RunId,
                runRevision: pending.RunRevision,
                userTurnId: pending.UserTurnId,
                toolCallId: pending.CallId,
                approvedResourceReferences: approvedResourceReferences,
                approvedResourceClaims: approvedResourceClaims,
                approvedResourceCapabilities: approvedResourceCapabilities,
                advertisedDescriptor: advertisedDescriptor,
                advertisedOwnerPackageId: advertisedOwnerPackageId,
                advertisedInvocation: advertisedInvocation,
                expectedExecutionBinding: _executionBinding,
                expectedExecutionTargetConfigurationGeneration:
                    _executionTargetConfigurationGenerationByCallId.GetValueOrDefault(pending.CallId),
                enforceExpectedExecutionContext: true,
                dispatchStarted: dispatchStarted,
                cancellationToken: cancellationToken);
        }
        finally
        {
            if (!advertisedDescriptor.IsReadOnly)
            {
                InvalidateReadOnlyToolResultCache();
            }
            if (pending.ToolExecutionId is { } executionId)
            {
                await _toolService.ReleasePreparedInvocationAsync(executionId).ConfigureAwait(false);
            }
        }
    }

    private static bool IsCacheableReadOnlyTool(
        string toolId,
        IReadOnlyDictionary<string, AgentToolDescriptor> availableToolsById)
        => availableToolsById.TryGetValue(toolId, out var descriptor) && descriptor.IsReadOnly
           && !(toolId == "delegate_tasks" && descriptor.SourceId == AgentDelegationProtocol.SubagentsPackage);

    private bool HasTransientResourceCapabilities(string callId)
        => _approvedResourceCapabilitiesByCallId.GetValueOrDefault(callId)?.Count > 0;

    private string BuildToolCallCacheKey(AgentToolCallRequest call)
        => string.Concat(
            call.ToolId,
            "\n",
            _allowOutsideConfiguredScopeByCallId.GetValueOrDefault(call.CallId) ? "outside-approved" : "configured-scope",
            "\n",
            _executionTargetConfigurationGenerationByCallId.GetValueOrDefault(call.CallId) ?? string.Empty,
            "\n",
            string.Join("\n", (_approvedResourceReferencesByCallId.GetValueOrDefault(call.CallId) ?? []).Order(StringComparer.Ordinal)),
            "\n",
            string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson.Trim());

    private static AgentToolResult CreateDuplicateReadOnlyToolResult(string toolId, AgentToolResult cached)
        => new(
            toolId,
            $"Skipped duplicate read-only tool call for '{toolId}' and reused the existing result.",
            Content: string.IsNullOrWhiteSpace(cached.Content)
                ? $"### Duplicate read-only tool call skipped\n\nTool '{toolId}' was already executed with the same arguments earlier in this run. Reuse the earlier result instead of repeating the call."
                : $"### Duplicate read-only tool call skipped\n\nTool '{toolId}' was already executed with the same arguments earlier in this run. Reusing the earlier result below.\n\n{cached.Content}",
            StructuredPayloadJson: cached.StructuredPayloadJson,
            Sources: cached.Sources,
            WasTruncated: cached.WasTruncated,
            BackendId: cached.BackendId,
            PresentationPayloadJson: cached.PresentationPayloadJson)
        {
            RequiresPromptContextRefresh = cached.RequiresPromptContextRefresh,
        };

    internal void InvalidateReadOnlyToolResultCache()
    {
        lock (_readOnlyToolResultCacheSync)
        {
            _readOnlyToolResultCache.Clear();
        }
    }

    internal async ValueTask<AgentToolCallOutcome> RecordUnexecutedToolCallAsync(
        AgentToolCallRequest toolCall,
        string summary)
    {
        try
        {
            var result = new AgentToolResult(
                toolCall.ToolId,
                summary,
                Content: $"### Tool call canceled\n\n{summary}",
                IsError: true,
                ErrorCode: "tool-batch-canceled");
            await _toolService.ReleasePreparedInvocationAsync(GetToolExecution(toolCall.CallId).ExecutionId).ConfigureAwait(false);
            CompleteToolExecution(
                toolCall,
                result,
                AgentToolExecutionStatus.Failed,
                "tool-batch-canceled");
            return new AgentToolCallOutcome(AgentToolCallOutcomeKind.Executed, Result: result);
        }
        catch (AgentRunTranscriptWriteRejectedException)
        {
            return new AgentToolCallOutcome(AgentToolCallOutcomeKind.Failed);
        }
    }

    internal sealed record ExecutedToolResult(
        AgentToolCallRequest ToolCall,
        AgentToolResult Result,
        long ElapsedMilliseconds,
        bool WasReadOnlyCacheHit);

    private sealed record ResolvedToolResult(
        AgentToolResult Result,
        bool WasReadOnlyCacheHit);
}
