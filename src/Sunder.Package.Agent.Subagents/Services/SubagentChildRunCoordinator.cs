using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IChildRunExecutorService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Child_Run_Executor.IChildRunExecutorService;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Subagents.Runtime;
using Sunder.Package.Agent.Subagents.Models;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Subagents.Services;

internal sealed partial class SubagentChildRunCoordinator(
    IServiceProviders<IChildRunExecutorService> executors,
    SubagentDescriptorSchema descriptors,
    SubagentPermissionStatusAdapter permissionStatusAdapter,
    SubagentBatchResultRenderer resultRenderer)
{
    private readonly SubagentDescriptorSchema _descriptors = descriptors;
    private readonly SubagentPermissionStatusAdapter _permissionStatusAdapter = permissionStatusAdapter;
    private readonly SubagentBatchResultRenderer _resultRenderer = resultRenderer;

    public async ValueTask<(SubagentChildRunEnvironment? Environment, SubagentTaskResult? Failure)> PrepareAsync(
        AgentToolExecutionContext context,
        string resultToolId,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (context.SessionId is null || context.RunId is null || context.RunRevision is null || string.IsNullOrWhiteSpace(context.ToolCallId))
        {
            return (null, _permissionStatusAdapter.CreateTaskFailure(resultToolId, "Task tool requires an active parent run context.", "task-context-missing"));
        }

        var parentProfile = string.IsNullOrWhiteSpace(context.ProfileId) ? null
            : await _descriptors.ResolveProfileAsync(context.ProfileId, token).ConfigureAwait(false);
        if (parentProfile is null)
        {
            return (null, _permissionStatusAdapter.CreateTaskFailure(resultToolId, "Task tool requires the base Agent runtime catalog extension.", "task-runtime-unavailable"));
        }

        var childRunExecutorReference = (await executors.ListAsync(token).ConfigureAwait(false)).Providers
            .Where(item => item.State == ServiceProviderState.Active && !item.RetirementToken.IsCancellationRequested)
            .OrderByDescending(IsOwnerExecutor).FirstOrDefault();
        if (childRunExecutorReference is null)
        {
            return (null, _permissionStatusAdapter.CreateTaskFailure(resultToolId, "Task tool requires the base Agent child-run executor extension.", "task-child-executor-unavailable"));
        }

        if (string.IsNullOrWhiteSpace(context.Workspace?.WorkspaceId))
        {
            return (null, _permissionStatusAdapter.CreateTaskFailure(resultToolId, "Task tool requires an active workspace.", "task-workspace-unavailable"));
        }

        var support = await _descriptors.GetDelegationSupportAsync(parentProfile, token).ConfigureAwait(false);
        if (!support.SupportsSubagents)
        {
            return (null, _permissionStatusAdapter.CreateTaskFailure(resultToolId, "The task tool is only available to profiles using a behavior loop with subagent support.", "task-loop-disabled"));
        }

        await childRunExecutorReference.EnsureCurrentAsync(token).ConfigureAwait(false);
        var owner = IsOwnerExecutor(childRunExecutorReference);
        return (new SubagentChildRunEnvironment(context, parentProfile, childRunExecutorReference,
            support.DurableAdmission && owner, support.BackgroundAdmission && owner, support.ChildSteering && owner), null);
    }

    private static bool IsOwnerExecutor(ServiceProvider<IChildRunExecutorService> provider)
        => provider.PackageId == "younics.ai.agent" && provider.ProviderId == "agent.child.runs";

    public async ValueTask<SubagentTaskResult> RunAsync(
        SubagentChildRunEnvironment environment,
        string resultToolId,
        SubagentTaskRequest request,
        SubagentRecord subagent,
        CancellationToken cancellationToken, int slot = 0, bool background = false)
    {
        var childProfile = BuildChildProfile(environment.ParentProfile, subagent);
        var childSessionTitle = string.IsNullOrWhiteSpace(request.Description)
            ? subagent.DisplayName
            : request.Description.Trim();
        var context = environment.Context;
        var executor = environment.ChildRunExecutorReference;
        var kind = environment.DurableAdmission ? AgentDelegationProtocol.AdmissionKind(slot, background) : "subagent";
        if (request.SteerRunId.HasValue)
        {
            if (!environment.ChildSteering || resultToolId != SubagentConstants.TaskToolId)
                return _permissionStatusAdapter.CreateTaskFailure(resultToolId,
                    "This executor cannot steer an existing child run.", "subagent-steering-unavailable");
            kind = AgentDelegationProtocol.ChildSteering;
        }
        if (executor.RetirementToken.IsCancellationRequested)
        {
            return _permissionStatusAdapter.CreateTaskFailure(
                resultToolId,
                "The child-run executor package became unavailable before the task started.",
                AgentToolResultErrorCodes.PackageUnavailable);
        }

        AgentChildRunResult result;
            var retirementToken = executor.RetirementToken;
            using var invocation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                retirementToken);
            try
            {
                await executor.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
                if (subagent.WorkspaceDigest is not null && (!IsOwnerExecutor(executor)
                    || !await _descriptors.StillEnabledAsync(environment, subagent, invocation.Token).ConfigureAwait(false)))
                    return _permissionStatusAdapter.CreateTaskFailure(resultToolId,
                        "The workspace subagent or its parent changed. Refresh Subagents and review the assignment.", "subagent-not-enabled");
                result = await executor.Service.RunChildAsync(new AgentChildRunRequest
                {
                    ParentSessionId = context.SessionId!.Value, ParentRunId = context.RunId!.Value, ParentRunRevision = context.RunRevision!.Value,
                    ParentToolCallId = context.ToolCallId!, WorkspaceId = context.Workspace!.WorkspaceId, TaskId = request.TaskId,
                    ChildProfile = childProfile, UserMessage = request.Prompt!, Title = childSessionTitle,
                    AgentKind = kind,
                }, invocation.Token);
                await executor.EnsureCurrentAsync(invocation.Token).ConfigureAwait(false);
                if (retirementToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return _permissionStatusAdapter.CreateTaskFailure(
                        resultToolId,
                        $"Child-run executor package '{executor.PackageId}' became unavailable while the task was running.",
                        AgentToolResultErrorCodes.PackageUnavailable);
                }
            }
            catch (Exception exception) when (AgentProviderAvailability.IsUnavailable(exception, retirementToken, cancellationToken))
            {
                return _permissionStatusAdapter.CreateTaskFailure(
                    resultToolId,
                    $"Child-run executor package '{executor.PackageId}' became unavailable while the task was running.",
                    AgentToolResultErrorCodes.PackageUnavailable);
            }
        if (request.SteerRunId.HasValue)
        {
            if (result.Status != AgentRunStatus.Running)
                return _permissionStatusAdapter.CreateTaskFailure(resultToolId, result.Summary, "subagent-steering-rejected");
            var accepted = _resultRenderer.BuildChildSessionPayload(result, subagent, childSessionTitle, SubagentTaskResultState.SteeringAccepted);
            return new(SubagentTaskResultState.SteeringAccepted, new AgentToolResult
            {
                ToolId = resultToolId, Summary = result.Summary, Content = result.Summary,
                BackendId = result.SessionId.ToString("N"), StructuredPayloadJson = accepted,
                IsError = false, WasTruncated = false, RequiresPromptContextRefresh = false,
                Sources = null, ErrorCode = null, PresentationPayloadJson = null,
            });
        }
        var state = SubagentPermissionStatusAdapter.ToTaskState(result.Status, environment.DurableAdmission);
        var payload = _resultRenderer.BuildChildSessionPayload(result, subagent, childSessionTitle, state,
            state == SubagentTaskResultState.Queued && environment.DurableAdmission ? slot : null);
        return _permissionStatusAdapter.AdaptChildResult(resultToolId, result, subagent, payload, environment.DurableAdmission);
    }

    internal static AgentProfileRecord BuildChildProfile(AgentProfileRecord parentProfile, SubagentRecord subagent)
    {
        var now = new SunderRpcOffsetDateTime(DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        var source = subagent.WorkspaceDigest is { } digest ? $"{subagent.SubagentId}:{digest}" : subagent.SubagentId;
        var profileId = $"subagent-{source}-{BuildProfileSnapshotId(parentProfile, subagent)}";
        var parentChatBinding = FindModelBinding(parentProfile, AgentModelCapabilityKinds.Chat);
        var hasChatOverride = !string.IsNullOrWhiteSpace(subagent.ChatProviderId);
        var chatProviderId = hasChatOverride ? subagent.ChatProviderId : parentChatBinding?.ProviderId ?? parentProfile.ChatProviderId;
        var chatModelId = hasChatOverride ? subagent.ChatModelId : parentChatBinding?.ModelId ?? parentProfile.ChatModelId;
        var chatSettingsJson = hasChatOverride ? subagent.ChatModelSettingsJson : parentChatBinding?.SettingsJson;
        var embeddingBinding = FindModelBinding(parentProfile, AgentModelCapabilityKinds.Embedding);
        var bindings = new List<AgentProfileModelBindingRecord>();
        if (!string.IsNullOrWhiteSpace(chatProviderId) || !string.IsNullOrWhiteSpace(chatModelId))
        {
            bindings.Add(new AgentProfileModelBindingRecord { ProfileId = profileId, CapabilityKind = AgentModelCapabilityKinds.Chat,
                ProviderId = chatProviderId, ModelId = chatModelId, SettingsJson = chatSettingsJson, UpdatedAtUtc = now });
        }

        if (embeddingBinding is not null)
        {
            bindings.Add(embeddingBinding with { ProfileId = profileId, UpdatedAtUtc = now });
        }

        return new AgentProfileRecord
        {
            ProfileId = profileId, DisplayName = subagent.DisplayName, Description = subagent.Description, Instructions = subagent.Instructions,
            ChatProviderId = chatProviderId, ChatModelId = chatModelId,
            EmbeddingProviderId = embeddingBinding?.ProviderId ?? parentProfile.EmbeddingProviderId,
            EmbeddingModelId = embeddingBinding?.ModelId ?? parentProfile.EmbeddingModelId,
            CreatedAtUtc = now, UpdatedAtUtc = now, ModelBindings = bindings,
            SelectableCapabilityAssignments = subagent.SelectableCapabilityAssignments ?? [],
            BehaviorLoopId = AgentBehaviorLoopIds.Default, BehaviorLoopSourceId = null, BehaviorLoopSettingsJson = null, IsInternal = true,
        };
    }

    private static AgentProfileModelBindingRecord? FindModelBinding(AgentProfileRecord profile, string capabilityKind)
        => profile.ModelBindings?.FirstOrDefault(binding =>
            string.Equals(binding.CapabilityKind, capabilityKind, StringComparison.OrdinalIgnoreCase));

    private static string BuildProfileSnapshotId(
        AgentProfileRecord parentProfile,
        SubagentRecord subagent)
    {
        var snapshot = JsonSerializer.Serialize(new
        {
            ParentProfileId = parentProfile.ProfileId,
            ParentUpdatedAtUtc = parentProfile.UpdatedAtUtc,
            ParentModelBindings = parentProfile.ModelBindings,
            ParentChatProviderId = parentProfile.ChatProviderId,
            ParentChatModelId = parentProfile.ChatModelId,
            ParentEmbeddingProviderId = parentProfile.EmbeddingProviderId,
            ParentEmbeddingModelId = parentProfile.EmbeddingModelId,
            SubagentId = subagent.SubagentId,
            SubagentUpdatedAtUtc = subagent.UpdatedAtUtc,
            SubagentChatProviderId = subagent.ChatProviderId,
            SubagentChatModelId = subagent.ChatModelId,
            subagent.ChatModelSettingsJson,
            subagent.Instructions,
            subagent.SelectableCapabilityAssignments,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot)))
            .ToLowerInvariant()[..16];
    }
}

internal sealed partial record SubagentChildRunEnvironment(
    AgentToolExecutionContext Context,
    AgentProfileRecord ParentProfile,
    ServiceProvider<IChildRunExecutorService> ChildRunExecutorReference,
    bool DurableAdmission,
    bool BackgroundAdmission = false,
    bool ChildSteering = false);
