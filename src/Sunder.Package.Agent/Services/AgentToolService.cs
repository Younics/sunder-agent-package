using System.Text.Json;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentToolService(
    AgentSessionService sessionService,
    AgentWorkspaceService workspaceService,
    AgentExecutionTargetService executionTargetService,
    IServiceProviders<AgentServices.IToolSourceService> sources,
    IServiceProviders<AgentServices.IToolExecutionObservedService> observedExecutions,
    AgentAttachmentService? attachmentStore = null,
    AgentRunShellCommands? shellCommands = null,
    AgentRunEventLogger? eventLogger = null)
{
    private readonly AgentSessionService _sessionService = sessionService;
    private readonly AgentWorkspaceService _workspaceService = workspaceService;
    private readonly AgentExecutionTargetService _executionTargetService = executionTargetService;
    private readonly IServiceProviders<AgentServices.IToolSourceService> _sources = sources;
    private readonly IServiceProviders<AgentServices.IToolExecutionObservedService> _observedExecutions = observedExecutions;
    private readonly AgentAttachmentService? _toolAttachmentStore = attachmentStore;

    internal async Task<AgentToolInvocationReference?> ResolvePreparedInvocationAsync(
        AgentToolDescriptor advertisedDescriptor,
        string ownerPackageId,
        string? executionTargetOwnerPackageId,
        AgentProfileRecord profile,
        Guid sessionId,
        AgentWorkspaceRecord workspace,
        string? executionTargetConfigurationGeneration,
        CancellationToken cancellationToken)
    {
        var (sourceContext, executionTarget) = await CreateSourceContextAsync(
                sessionId,
                profile,
                workspace,
                cancellationToken)
            .ConfigureAwait(false);
        var context = sourceContext with
        {
            ExecutionTargetConfigurationGeneration = executionTargetConfigurationGeneration,
        };
        var matches = (await ListOwnedRuntimeToolCandidatesAsync(context, executionTarget, cancellationToken)
                .ConfigureAwait(false))
            .Where(candidate => IsSameAdvertisedTool(advertisedDescriptor, candidate.RuntimeTool.Descriptor)
                                && string.Equals(
                                    ownerPackageId,
                                    candidate.Invocation.OwnerPackageId,
                                    StringComparison.Ordinal)
                                && string.Equals(
                                    executionTargetOwnerPackageId,
                                    candidate.Invocation.ExecutionTargetOwnerPackageId,
                                    StringComparison.Ordinal)
                                 && IsInvocationAvailable(candidate.Invocation))
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0].Invocation : null;
    }

    internal async Task<AgentToolResult> ExecuteAsync(
        string toolId,
        string argumentsJson,
        Guid? sessionId = null,
        string? profileId = null,
        AgentWorkspaceRecord? workspace = null,
        bool allowOutsideConfiguredScope = false,
        Guid? runId = null,
        long? runRevision = null,
        Guid? userTurnId = null,
        string? toolCallId = null,
        IReadOnlyList<string>? approvedResourceReferences = null,
        IReadOnlyList<AgentResourceClaim>? approvedResourceClaims = null,
        IReadOnlyList<string>? approvedResourceCapabilities = null,
        CancellationToken cancellationToken = default,
        AgentToolDescriptor? advertisedDescriptor = null,
        string? advertisedOwnerPackageId = null,
        AgentToolInvocationReference? advertisedInvocation = null,
        AgentWorkspaceBindingRecord? expectedExecutionBinding = null,
        string? expectedExecutionTargetConfigurationGeneration = null,
        bool enforceExpectedExecutionContext = false,
        Action? dispatchStarted = null)
    {
        var effectiveProfileId = string.IsNullOrWhiteSpace(profileId) ? null : profileId;
        var executionBinding = ResolveExecutionBinding(workspace);
        var executionTarget = await ResolveExecutionTargetAsync(executionBinding, advertisedInvocation, cancellationToken).ConfigureAwait(false);
        var dispatchObserved = 0;
        Action? observeDispatch = dispatchStarted is null
            ? null
            : () =>
            {
                dispatchStarted();
                Volatile.Write(ref dispatchObserved, 1);
            };
        if (!IsCurrentWorkspaceExecutionContext(
                workspace,
                enforceExpectedExecutionContext ? expectedExecutionBinding : executionBinding))
        {
            return PermissionContextChangedResult(toolId);
        }
        var context = new AgentToolExecutionContext(sessionId, effectiveProfileId, workspace, executionBinding, allowOutsideConfiguredScope, runId, runRevision, userTurnId, toolCallId)
        {
            TranscriptEpoch = ResolveTranscriptEpoch(sessionId),
            ApprovedResourceReferences = approvedResourceReferences ?? [],
            ApprovedResourceClaims = approvedResourceClaims ?? [],
            ApprovedResourceCapabilities = approvedResourceCapabilities ?? [],
            ExecutionTarget = executionTarget?.Reference,
            ExecutionTargetConfigurationGeneration = expectedExecutionTargetConfigurationGeneration,
            DispatchStarted = observeDispatch,
        };
        try
        {
            var resolvedTool = await ResolveAdvertisedToolAsync(
                toolId,
                context,
                advertisedDescriptor,
                advertisedOwnerPackageId,
                advertisedInvocation,
                executionTarget,
                cancellationToken);
            if (resolvedTool is null)
            {
                return new AgentToolResult(
                    toolId,
                    $"Tool '{toolId}' was not in the ready, assigned tool catalog for this run.",
                    Content: $"### Tool denied\n\nTool '{toolId}' was not advertised as ready and assigned for this run.",
                    IsError: true,
                    ErrorCode: AgentToolSecurityErrorCodes.NotAdvertised);
            }
            if (!await IsCurrentExecutionTargetConfigurationAsync(
                    context,
                    resolvedTool.Invocation,
                    cancellationToken).ConfigureAwait(false))
            {
                return PermissionContextChangedResult(toolId);
            }
            var reserveShell = shellCommands is not null && AgentRunShellCommands.IsRunCommand(resolvedTool.Invocation, context);
            var executionContext = context with
            {
                ResourceOperation = CreateResourceOperation(
                    context,
                    resolvedTool.Invocation,
                    reserveShell ? AgentShellCommandReservation.ReserveAction : ResolveActionId(toolId),
                    canIssueOutsideAuthority: false),
            };
            var request = new AgentToolRequest(toolId, argumentsJson);
            await resolvedTool.Invocation.SourceProvider.EnsureCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (resolvedTool.Invocation.ExecutionTargetProvider is { } target)
                await target.EnsureCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (resolvedTool.Invocation.ObservedExecutionProvider is { } observed)
                await observed.EnsureCurrentAsync(cancellationToken).ConfigureAwait(false);
            var result = await StartWorkspaceBoundInvocation(
                resolvedTool.Profile,
                workspace,
                enforceExpectedExecutionContext ? expectedExecutionBinding : executionBinding,
                PermissionContextChangedResult(toolId),
                () => ExecuteToolAsync(
                    resolvedTool.Invocation,
                    executionContext,
                    request,
                    cancellationToken)).ConfigureAwait(false);
            if (reserveShell && result.ErrorCode == AgentShellCommandReservation.Reserved)
            {
                // Reserve does not execute anything. Check the approved workspace again at
                // the actual launch, after both Shell and Agent have journaled the ticket.
                ValueTask<AgentToolResult?> StartInWorkspace(AgentServices.IExecutionCommandsService issuer,
                    AgentCommandTicket ticket, CancellationToken token)
                    => StartWorkspaceBoundInvocation<AgentToolResult?>(resolvedTool.Profile, workspace, executionBinding, PermissionContextChangedResult(toolId),
                        async () => { await issuer.StartCommandAsync(ticket, token).ConfigureAwait(false); return null; });
                return await shellCommands!.ExecuteReservedAsync(resolvedTool.Invocation, executionContext, result,
                    StartInWorkspace, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                return await AdoptToolImageAsync(result, context, cancellationToken, resolvedTool.Invocation.OwnerPackageId)
                    .ConfigureAwait(false);
            }
            catch (ToolMediaQuotaException error)
            {
                return new(toolId, error.Message,
                    Content: $"{error.Message} Do not retry this call.",
                    IsError: true, ErrorCode: "tool-media-quota-exceeded");
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or FormatException or InvalidOperationException)
            { return new(toolId, "Tool image rejected", Content: "The returned image could not be validated or stored. No image was sent to the model.", IsError: true, ErrorCode: "tool-image-invalid"); }
        }
        catch (SunderRpcException ex) when (!cancellationToken.IsCancellationRequested
            && AgentFailurePresentationPolicy.IsDeadline(ex)
            && advertisedOwnerPackageId == AgentDelegationProtocol.SubagentsPackage && toolId is "task" or "delegate_tasks"
            && sessionId.HasValue && runId.HasValue && runRevision.HasValue && toolCallId is not null
            && Volatile.Read(ref dispatchObserved) != 0)
        {
            return _sessionService.Store.ReadChildAdmissionReceipts(new(runId.Value, sessionId.Value, runRevision.Value), toolCallId)
                ?? throw new AgentDelegationDeadlineException(ex);
        }
        catch (SunderRpcException ex) when (!cancellationToken.IsCancellationRequested
            && (ex.Error.Kind is SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Unavailable)
            && (Volatile.Read(ref dispatchObserved) != 0
                || ex.Error.DispatchState == SunderRpcDispatchState.PossiblyDispatched
                || ex.Error.RetrySafety == SunderRpcRetrySafety.Unsafe))
        {
            return ToolTransportOutcomeAmbiguousResult(toolId, ex.Message);
        }
        catch (SunderRpcException ex) when (AgentProviderAvailability.IsUnavailable(ex, cancellationToken))
        {
            return PackageUnavailableResult(toolId, ex.Message);
        }
        catch (OperationCanceledException ex) when (
            !cancellationToken.IsCancellationRequested
            && Volatile.Read(ref dispatchObserved) != 0)
        {
            return ToolTransportOutcomeAmbiguousResult(toolId, ex.Message);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new AgentToolResult(
                toolId,
                $"Tool '{toolId}' timed out or was canceled before it completed: {ex.Message}",
                Content: $"### Tool execution failed\n\nTool '{toolId}' timed out or was canceled before it completed.\n\n{ex.Message}",
                IsError: true,
                ErrorCode: AgentToolResultErrorCodes.ToolExecutionException);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!AgentServiceExceptionPolicy.IsFatal(ex) && Volatile.Read(ref dispatchObserved) != 0)
        {
            return ToolTransportOutcomeAmbiguousResult(toolId, ex.Message);
        }
        catch (Exception ex) when (!AgentServiceExceptionPolicy.IsFatal(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new AgentToolResult(
                toolId,
                $"Tool '{toolId}' failed: {ex.Message}",
                Content: $"### Tool execution failed\n\n{ex.Message}",
                IsError: true,
                ErrorCode: AgentToolResultErrorCodes.ToolExecutionException);
        }
    }

    private static AgentToolResult ToolTransportOutcomeAmbiguousResult(string toolId, string message)
        => new(
            toolId,
            $"Tool '{toolId}' may have been dispatched. Its effects are unknown.",
            Content: $"### Tool outcome is uncertain\n\nEffects may have occurred. Verify current state before retrying.\n\n{message}",
            IsError: true,
            ErrorCode: AgentToolResultErrorCodes.ToolOutcomeAmbiguous);

    internal async Task<AgentToolResult?> PreflightExecutionAsync(
        string toolId,
        string argumentsJson,
        Guid? sessionId = null,
        string? profileId = null,
        AgentWorkspaceRecord? workspace = null,
        bool allowOutsideConfiguredScope = false,
        Guid? runId = null,
        long? runRevision = null,
        Guid? userTurnId = null,
        string? toolCallId = null,
        IReadOnlyList<string>? approvedResourceReferences = null,
        IReadOnlyList<AgentResourceClaim>? approvedResourceClaims = null,
        IReadOnlyList<string>? approvedResourceCapabilities = null,
        CancellationToken cancellationToken = default,
        AgentToolDescriptor? advertisedDescriptor = null,
        string? advertisedOwnerPackageId = null,
        AgentToolInvocationReference? advertisedInvocation = null,
        AgentWorkspaceBindingRecord? expectedExecutionBinding = null,
        string? expectedExecutionTargetConfigurationGeneration = null,
        bool enforceExpectedExecutionContext = false)
    {
        var effectiveProfileId = string.IsNullOrWhiteSpace(profileId) ? null : profileId;
        var executionBinding = ResolveExecutionBinding(workspace);
        var executionTarget = await ResolveExecutionTargetAsync(executionBinding, advertisedInvocation, cancellationToken).ConfigureAwait(false);
        if (!IsCurrentWorkspaceExecutionContext(
                workspace,
                enforceExpectedExecutionContext ? expectedExecutionBinding : executionBinding))
        {
            return PermissionContextChangedResult(toolId);
        }
        var context = new AgentToolExecutionContext(
            sessionId,
            effectiveProfileId,
            workspace,
            executionBinding,
            allowOutsideConfiguredScope,
            runId,
            runRevision,
            userTurnId,
            toolCallId)
        {
            TranscriptEpoch = ResolveTranscriptEpoch(sessionId),
            ApprovedResourceReferences = approvedResourceReferences ?? [],
            ApprovedResourceClaims = approvedResourceClaims ?? [],
            ApprovedResourceCapabilities = approvedResourceCapabilities ?? [],
            ExecutionTarget = executionTarget?.Reference,
            ExecutionTargetConfigurationGeneration = expectedExecutionTargetConfigurationGeneration,
        };
        ResolvedTool? resolvedTool;
        try
        {
            resolvedTool = await ResolveAdvertisedToolAsync(
                toolId,
                context,
                advertisedDescriptor,
                advertisedOwnerPackageId,
                advertisedInvocation,
                executionTarget,
                cancellationToken);
        }
        catch (SunderRpcException ex) when (AgentProviderAvailability.IsUnavailable(ex, cancellationToken))
        {
            return PackageUnavailableResult(toolId, ex.Message);
        }
        if (resolvedTool is null)
        {
            return null;
        }
        try
        {
            if (!await IsCurrentExecutionTargetConfigurationAsync(
                    context,
                    resolvedTool.Invocation,
                    cancellationToken).ConfigureAwait(false))
            {
                return PermissionContextChangedResult(toolId);
            }
        }
        catch (SunderRpcException ex) when (AgentProviderAvailability.IsUnavailable(ex, cancellationToken))
        {
            return PackageUnavailableResult(toolId, ex.Message);
        }
        catch (Exception ex) when (IsConfigurationFailure(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PermissionContextChangedResult(toolId);
        }
        AgentToolResult? result;
        try
        {
            var executionContext = context with
            {
                ResourceOperation = CreateResourceOperation(
                    context,
                    resolvedTool.Invocation,
                    ResolveActionId(toolId),
                    canIssueOutsideAuthority: false),
            };
            result = await StartWorkspaceBoundInvocation<AgentToolResult?>(
                resolvedTool.Profile,
                workspace,
                enforceExpectedExecutionContext ? expectedExecutionBinding : executionBinding,
                PermissionContextChangedResult(toolId),
                () => resolvedTool.Invocation.SourceProvider.Service.PreflightAsync(
                    executionContext,
                    new AgentToolRequest(toolId, argumentsJson),
                    cancellationToken)).ConfigureAwait(false);
        }
        catch (SunderRpcException ex) when (AgentProviderAvailability.IsUnavailable(ex, cancellationToken))
        {
            return PackageUnavailableResult(toolId, ex.Message);
        }
        if (result is null || result.IsError)
        {
            return result;
        }

        return new AgentToolResult(
            toolId,
            "Tool preflight returned an invalid non-error skip result.",
            Content: "### Tool not dispatched\n\nThe tool preflight did not return a valid failure result, so execution was skipped.",
            IsError: true,
            ErrorCode: AgentToolResultErrorCodes.ToolExecutionException);
    }

    public async Task<AgentPermissionRequest?> BuildPermissionRequestAsync(
        string toolId,
        string argumentsJson,
        Guid? sessionId = null,
        string? profileId = null,
        AgentWorkspaceRecord? workspace = null,
        Guid? runId = null,
        long? runRevision = null,
        Guid? userTurnId = null,
        string? toolCallId = null,
        CancellationToken cancellationToken = default,
        AgentToolDescriptor? advertisedDescriptor = null)
    {
        var resolution = await ResolvePermissionRequirementAsync(
            toolId,
            argumentsJson,
            sessionId,
            profileId,
            workspace,
            runId,
            runRevision,
            userTurnId,
            toolCallId,
            advertisedDescriptor: advertisedDescriptor,
            advertisedOwnerPackageId: null,
            cancellationToken: cancellationToken);
        if (resolution is null)
        {
            return CreateDeniedPermissionRequest(
                toolId,
                $"Tool '{toolId}' was not in the ready, assigned tool catalog for this run.");
        }

        return string.IsNullOrWhiteSpace(resolution.DeniedReason)
            ? resolution.PermissionRequest
            : CreateDeniedPermissionRequest(toolId, resolution.DeniedReason);
    }

    internal async Task<AgentToolPermissionResolution?> ResolvePermissionRequirementAsync(
        string toolId,
        string argumentsJson,
        Guid? sessionId,
        string? profileId,
        AgentWorkspaceRecord? workspace,
        Guid? runId,
        long? runRevision,
        Guid? userTurnId,
        string? toolCallId,
        AgentToolDescriptor? advertisedDescriptor,
        string? advertisedOwnerPackageId = null,
        AgentToolInvocationReference? advertisedInvocation = null,
        CancellationToken cancellationToken = default,
        Guid? prepareExecutionId = null,
        IReadOnlyList<string>? retainedCapabilities = null,
        AgentWorkspaceBindingRecord? expectedExecutionBinding = null,
        bool enforceExpectedExecutionContext = false,
        bool requireReadiness = true)
    {
        var effectiveProfileId = string.IsNullOrWhiteSpace(profileId) ? null : profileId;
        var executionBinding = ResolveExecutionBinding(workspace);
        var executionTarget = await ResolveExecutionTargetAsync(executionBinding, advertisedInvocation, cancellationToken).ConfigureAwait(false);
        var context = new AgentToolExecutionContext(
            sessionId,
            effectiveProfileId,
            workspace,
            executionBinding,
            RunId: runId,
            RunRevision: runRevision,
            UserTurnId: userTurnId,
            ToolCallId: toolCallId)
        {
            TranscriptEpoch = ResolveTranscriptEpoch(sessionId),
            ExecutionTarget = executionTarget?.Reference,
        };
        ResolvedTool? resolvedTool;
        try
        {
            resolvedTool = await ResolveAdvertisedToolAsync(
                toolId,
                context,
                advertisedDescriptor,
                advertisedOwnerPackageId,
                advertisedInvocation,
                executionTarget,
                cancellationToken,
                requireReadiness);
        }
        catch (SunderRpcException ex) when (AgentProviderAvailability.IsUnavailable(ex, cancellationToken))
        {
            if (advertisedDescriptor is null || advertisedInvocation is null)
            {
                return null;
            }

            return new AgentToolPermissionResolution(
                advertisedDescriptor,
                PermissionRequest: null,
                executionBinding,
                advertisedInvocation.ExecutionTarget,
                advertisedInvocation.OwnerPackageId,
                ex.Message);
        }
        if (resolvedTool is null)
        {
            return null;
        }
        if (!IsCurrentWorkspaceExecutionContext(
                workspace,
                enforceExpectedExecutionContext ? expectedExecutionBinding : executionBinding))
        {
            return Deny("The workspace paths or execution binding changed before permission planning began.");
        }

        string? executionTargetConfigurationGeneration;
        try
        {
            executionTargetConfigurationGeneration = await GetExecutionTargetConfigurationGenerationAsync(
                context,
                resolvedTool.Invocation,
                cancellationToken).ConfigureAwait(false);
        }
        catch (SunderRpcException ex) when (AgentProviderAvailability.IsUnavailable(ex, cancellationToken))
        {
            return Deny(ex.Message);
        }
        catch (Exception ex) when (IsConfigurationFailure(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Deny($"The execution-target configuration could not be captured safely: {ex.Message}");
        }

        context = context with
        {
            ExecutionTargetConfigurationGeneration = executionTargetConfigurationGeneration,
            ResourceOperation = CreateResourceOperation(
                context,
                resolvedTool.Invocation,
                actionId: string.Empty,
                canIssueOutsideAuthority: prepareExecutionId is not null),
        };

        AgentPermissionRequest? permissionRequest;
        try
        {
            permissionRequest = await AgentResourceAuthority.AcquireAsync(
                context.ResourceOperation is { CanIssueOutsideAuthority: true }
                    && resolvedTool.Invocation.ExecutionTarget?.SupportsFacet(AgentExecutionFacetIds.ResourceAuthority) == true,
                cancellationToken,
                token => resolvedTool.Invocation.SourceProvider.Service.PermissionAsync(
                    context, new AgentToolRequest(toolId, argumentsJson), token)).ConfigureAwait(false);
        }
        catch (SunderRpcException ex) when (AgentProviderAvailability.IsUnavailable(ex, cancellationToken))
        {
            return Deny(ex.Message);
        }

        string? deniedReason = null;
        if (permissionRequest is null && !resolvedTool.Descriptor.IsReadOnly)
        {
            if (sessionId is null
                || runId is null
                || runRevision is null
                || string.IsNullOrWhiteSpace(toolCallId)
                || workspace is null
                || string.IsNullOrWhiteSpace(resolvedTool.Descriptor.SourceId))
            {
                deniedReason = $"Mutating tool '{toolId}' has no permission policy and the execution context is insufficient for a durable approval.";
            }
            else
            {
                permissionRequest = new AgentPermissionRequest(
                    AgentPermissionService.GenericMutationActionId,
                    AgentPermissionService.GenericMutationBoundaryId,
                    $"Allow mutating tool '{resolvedTool.Descriptor.DisplayName}' to run?",
                    ToolId: resolvedTool.Descriptor.ToolId,
                    WorkspaceId: workspace.WorkspaceId,
                    BindingId: executionBinding?.BindingId,
                    ResourceDisplayName: resolvedTool.Descriptor.DisplayName,
                    ResourceReference: $"{resolvedTool.Descriptor.SourceKind}:{resolvedTool.Descriptor.SourceId}:{resolvedTool.Descriptor.ToolId}",
                    IsMutation: true);
            }
        }

        if (permissionRequest is not null)
        {
            permissionRequest = permissionRequest with
            {
                ToolId = string.IsNullOrWhiteSpace(permissionRequest.ToolId)
                    ? resolvedTool.Descriptor.ToolId
                    : permissionRequest.ToolId,
                WorkspaceId = string.IsNullOrWhiteSpace(permissionRequest.WorkspaceId)
                    ? workspace?.WorkspaceId
                    : permissionRequest.WorkspaceId,
                BindingId = string.IsNullOrWhiteSpace(permissionRequest.BindingId)
                    ? executionBinding?.BindingId
                    : permissionRequest.BindingId,
                IsMutation = permissionRequest.IsMutation || !resolvedTool.Descriptor.IsReadOnly,
            };
        }

        // PermissionAsync can have issued a one-use capability. Until a
        // validated resolution leaves this method we own its release, even
        // when the caller cancels during the second configuration read.
        var issued = permissionRequest?.ResourceCapabilities
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Except(retainedCapabilities ?? [], StringComparer.Ordinal).ToArray() ?? [];
        var transferred = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? currentGeneration;
            try
            {
                currentGeneration = await GetExecutionTargetConfigurationGenerationAsync(
                    context, resolvedTool.Invocation, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsConfigurationFailure(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Deny(ex is SunderRpcException rpc && AgentProviderAvailability.IsUnavailable(rpc)
                    ? ex.Message
                    : $"The execution-target configuration could not be revalidated safely: {ex.Message}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(executionTargetConfigurationGeneration, currentGeneration, StringComparison.Ordinal))
                return Deny("The execution-target configuration changed during permission planning.");
            if (!IsCurrentWorkspaceExecutionContext(
                    workspace, enforceExpectedExecutionContext ? expectedExecutionBinding : executionBinding))
                return Deny("The workspace paths or execution binding changed during permission planning.");
            if (issued.Length > 0 && prepareExecutionId is null)
                return Deny("The tool returned new resource authority without permission to issue it.");

            var resolution = new AgentToolPermissionResolution(
                resolvedTool.Descriptor, permissionRequest, executionBinding, resolvedTool.Invocation.ExecutionTarget,
                resolvedTool.Invocation.OwnerPackageId, deniedReason)
            {
                ExecutionTargetConfigurationGeneration = executionTargetConfigurationGeneration,
            };
            if (issued.Length > 0 && prepareExecutionId is { } id)
                _sessionService.PreparedTools.Retain(id, resolvedTool.Invocation, issued);
            transferred = true;
            return resolution;
        }
        finally
        {
            if (!transferred && issued.Length > 0)
                await AgentPreparedTools.ReleaseAuthorityAsync(resolvedTool.Invocation, issued, eventLogger?.EventLogger)
                    .ConfigureAwait(false);
        }

        AgentToolPermissionResolution Deny(string reason) => new(
            resolvedTool.Descriptor, null, executionBinding, resolvedTool.Invocation.ExecutionTarget,
            resolvedTool.Invocation.OwnerPackageId, reason);
    }

    private static bool IsConfigurationFailure(Exception error)
        => error is not (OperationCanceledException or SunderRpcException { IsAppStopping: true } or SunderRpcException { IsHandlerFailure: true })
           && !AgentServiceExceptionPolicy.IsFatal(error);
}
