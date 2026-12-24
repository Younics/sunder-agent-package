using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Subagents.Models;

namespace Sunder.Package.Agent.Subagents.Services;

internal sealed class SubagentDelegationOrchestrator(
    SubagentRequestParser requestParser,
    SubagentDescriptorSchema descriptors,
    SubagentChildRunCoordinator childRunCoordinator,
    SubagentPermissionStatusAdapter permissionStatusAdapter,
    SubagentBatchResultRenderer resultRenderer)
{
    private readonly SubagentRequestParser _requestParser = requestParser;
    private readonly SubagentDescriptorSchema _descriptors = descriptors;
    private readonly SubagentChildRunCoordinator _childRunCoordinator = childRunCoordinator;
    private readonly SubagentPermissionStatusAdapter _permissionStatusAdapter = permissionStatusAdapter;
    private readonly SubagentBatchResultRenderer _resultRenderer = resultRenderer;

    public async ValueTask<AgentToolResult> ExecuteAsync(
        AgentToolExecutionContext context,
        AgentToolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(request.ToolId, SubagentConstants.DelegateTasksToolId, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteBatchAsync(context, request.ArgumentsJson, cancellationToken);
        }

        if (!string.Equals(request.ToolId, SubagentConstants.TaskToolId, StringComparison.OrdinalIgnoreCase))
        {
            return _permissionStatusAdapter.CreateError(
                request.ToolId,
                $"Subagent tool '{request.ToolId}' is not supported.",
                "subagent-tool-unsupported");
        }

        if (!_requestParser.TryParseTask(request.ArgumentsJson, out var task, out var error))
        {
            return _permissionStatusAdapter.CreateError(request.ToolId, error!, "task-arguments-invalid");
        }

        var (environment, preparationFailure) = await _childRunCoordinator.PrepareAsync(context, SubagentConstants.TaskToolId, cancellationToken).ConfigureAwait(false);
        if (environment is null)
        {
            return preparationFailure!.ToolResult;
        }

        var enabled = await _descriptors.ListEnabledAsync(environment.ParentProfile, context.Workspace?.WorkspaceId, false, cancellationToken)
            .ConfigureAwait(false);
        if (!TryResolveSubagent(enabled, task, SubagentConstants.TaskToolId, out var subagent, out var resolutionFailure))
        {
            return resolutionFailure!.ToolResult;
        }

        return (await _childRunCoordinator.RunAsync(
            environment,
            SubagentConstants.TaskToolId,
            task,
            subagent!,
            cancellationToken)).ToolResult;
    }

    private async ValueTask<AgentToolResult> ExecuteBatchAsync(
        AgentToolExecutionContext context,
        string argumentsJson,
        CancellationToken cancellationToken)
    {
        if (!_requestParser.TryParseBatch(argumentsJson, out var batch, out var error))
        {
            return _permissionStatusAdapter.CreateError(
                SubagentConstants.DelegateTasksToolId,
                error!,
                "task-arguments-invalid");
        }

        var (environment, preparationFailure) = await _childRunCoordinator.PrepareAsync(context, SubagentConstants.DelegateTasksToolId, cancellationToken).ConfigureAwait(false);
        if (environment is null)
        {
            return preparationFailure!.ToolResult;
        }

        if (batch.Background && !environment.BackgroundAdmission)
        {
            return _permissionStatusAdapter.CreateError(SubagentConstants.DelegateTasksToolId,
                "This parent run does not support background delegation.", "subagent-background-unavailable");
        }
        var enabled = await _descriptors.ListEnabledAsync(environment.ParentProfile, context.Workspace?.WorkspaceId, false, cancellationToken)
            .ConfigureAwait(false);
        var resolvedTasks = new List<(SubagentTaskRequest Request, SubagentRecord Subagent)>(batch.Tasks.Count);
        foreach (var task in batch.Tasks)
        {
            if (!TryResolveSubagent(
                    enabled,
                    task,
                    SubagentConstants.DelegateTasksToolId,
                    out var subagent,
                    out var resolutionFailure))
            {
                return resolutionFailure!.ToolResult;
            }

            if (!await _permissionStatusAdapter.IsReadOnlySubagentAsync(subagent!, cancellationToken))
            {
                return _permissionStatusAdapter.CreateError(
                    SubagentConstants.DelegateTasksToolId,
                    $"Subagent '{subagent!.DisplayName}' is not read-only. Use the single task tool for subagents with mutating or unresolved capabilities.",
                    "subagent-batch-not-read-only");
            }

            resolvedTasks.Add((task, subagent!));
        }

        var executions = resolvedTasks
            .Select((task, slot) => _childRunCoordinator.RunAsync(
                environment!,
                SubagentConstants.DelegateTasksToolId,
                task.Request,
                task.Subagent,
                cancellationToken, slot, batch.Background).AsTask())
            .ToArray();
        var results = await Task.WhenAll(executions);
        if (results.Any(result => result.State == SubagentTaskResultState.Queued)
            && results.Any(result => result.State != SubagentTaskResultState.Queued))
        {
            var failure = results.First(result => result.State != SubagentTaskResultState.Queued).ToolResult;
            return _permissionStatusAdapter.CreateError(SubagentConstants.DelegateTasksToolId,
                $"The batch could not be admitted. No child was started. {failure.Summary}", "subagent-batch-not-admitted");
        }
        var result = _resultRenderer.BuildBatchResult(results);
        return batch.Background && results.All(child => child.State == SubagentTaskResultState.Queued)
            ? result with { Summary = "Read-only tasks accepted in the background.", ErrorCode = AgentToolResultErrorCodes.BackgroundChildAdmitted }
            : result;
    }

    private bool TryResolveSubagent(
        IReadOnlyList<SubagentRecord> enabled,
        SubagentTaskRequest request,
        string resultToolId,
        out SubagentRecord? subagent,
        out SubagentTaskResult? failure)
    {
        subagent = SubagentDescriptorSchema.ResolveEnabledSubagent(enabled, request.SubagentType);
        if (subagent is null)
        {
            failure = _permissionStatusAdapter.CreateTaskFailure(
                resultToolId,
                $"Subagent '{request.SubagentType}' is not enabled for this profile or its name is ambiguous. Use an enabled subagent ID.",
                "subagent-not-enabled");
            return false;
        }

        if (!SubagentService.IsUsable(subagent))
        {
            failure = _permissionStatusAdapter.CreateTaskFailure(
                resultToolId,
                $"Subagent '{subagent.DisplayName}' is missing a required description.",
                "subagent-description-required");
            return false;
        }

        failure = null;
        return true;
    }
}
