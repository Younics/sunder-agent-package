using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.Runtime;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.Services;

public sealed class AgentPermissionService(
    AgentLocalStore store,
    IServiceProviders<AgentServices.IPermissionSurfaceService> permissionSurfaces) : IAgentPermissionGateway
{
    internal const string GenericMutationActionId = "agent.tool.mutate";
    internal const string GenericMutationBoundaryId = "provider-requested-mutation";

    private static readonly AgentPermissionActionDescriptor GenericMutationAction = new(
        GenericMutationActionId,
        "Run mutating tools",
        "Controls provider-requested tools that can change state but do not supply a more specific permission policy.",
        [
            new AgentPermissionBoundaryDescriptor(
                GenericMutationBoundaryId,
                "Provider-requested mutation",
                "Ask before running a mutating tool without a tool-specific permission policy.",
                AgentPermissionDecision.Ask),
        ]);

    private readonly AgentLocalStore _store = store;
    private readonly object _policySyncRoot = new();

    public AgentSessionPermissionState GetSessionState(Guid sessionId)
        => _store.GetSessionPermissionState(sessionId);

    public void SetSessionUnrestrictedMode(Guid sessionId, bool isEnabled)
    {
        lock (_policySyncRoot)
        {
            _store.SetSessionUnrestrictedMode(sessionId, isEnabled);
        }
    }

    public async Task<IReadOnlyList<AgentPermissionActionDescriptor>> ListActionsAsync(
        CancellationToken cancellationToken = default)
    {
        var actions = new List<AgentPermissionActionDescriptor>();
        var catalog = await permissionSurfaces.ListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var provider in catalog.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.State != ServiceProviderState.Active)
            {
                continue;
            }
            try
            {
                var descriptor = await provider.Service.DescribeAsync(cancellationToken).ConfigureAwait(false);
                actions.AddRange(descriptor.Actions.Select(action => action with
                {
                    Boundaries = action.Boundaries.ToArray(),
                }));
            }
            catch (SunderRpcException exception) when (!cancellationToken.IsCancellationRequested
                && exception.Error.Kind is SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Unavailable)
            {
                // A withdrawn surface contributes no defaults to this decision.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return actions
            .Append(GenericMutationAction)
            .GroupBy(action => action.ActionId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(action => action.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<AgentPermissionOverride> ListOverrides()
        => _store.ListPermissionOverrides();

    public void SaveOverride(string actionId, string boundaryId, AgentPermissionDecision decision)
    {
        lock (_policySyncRoot)
        {
            _store.SavePermissionOverride(new AgentPermissionOverride(
                actionId,
                boundaryId,
                decision,
                DateTimeOffset.UtcNow));
        }
    }

    public void DeleteOverride(string actionId, string boundaryId)
    {
        lock (_policySyncRoot)
        {
            _store.DeletePermissionOverride(actionId, boundaryId);
        }
    }

    public AgentPendingPermissionRequestRecord SavePendingRequest(AgentPendingPermissionRequestRecord request)
        => _store.SavePendingPermissionRequest(request);

    public IReadOnlyList<AgentPendingPermissionRequestRecord> ListPendingRequests(Guid sessionId)
        => _store.ListPendingPermissionRequests(sessionId);

    public IReadOnlyList<AgentPendingPermissionRequestRecord> ListPendingRequestsForSessionTree(Guid sessionId)
        => _store.ListPendingPermissionRequestsForSessionTree(sessionId);

    internal AgentPendingPermissionRequestRecord? GetRequest(Guid sessionId, string requestId)
        => _store.GetPermissionRequest(sessionId, requestId);

    internal AgentPendingPermissionClaimResult TryClaimPendingRequest(Guid sessionId, string requestId)
        => _store.TryClaimPendingPermissionRequest(sessionId, requestId);

    internal (AgentPendingPermissionClaimResult Claim, AgentPendingPermissionDecisionResult? PolicyDenial)
        TryClaimPendingRequestForApproval(
            Guid sessionId,
            string requestId,
            IReadOnlyList<AgentPermissionActionDescriptor> actions,
            bool approveForSession = false)
    {
        lock (_policySyncRoot)
        {
            var request = _store.GetPendingPermissionRequest(sessionId, requestId);
            if (request is not null
                && EvaluateCore(sessionId, CreatePermissionRequest(request), actions).Decision
                    == AgentPermissionDecision.Deny)
            {
                var denial = _store.TryDenyPendingPermissionRequest(
                    sessionId,
                    requestId,
                    "Permission request denied by the current configured policy.");
                return (
                    new AgentPendingPermissionClaimResult(
                        AgentPendingPermissionClaimOutcome.AlreadyDecided,
                        request),
                    denial);
            }

            return (_store.TryClaimPendingPermissionRequest(sessionId, requestId, approveForSession), null);
        }
    }

    internal AgentPendingPermissionDecisionResult TryDenyPendingRequest(
        Guid sessionId,
        string requestId,
        string summary)
        => _store.TryDenyPendingPermissionRequest(sessionId, requestId, summary);

    internal bool CompleteClaimedRequest(
        AgentPendingPermissionRequestRecord request,
        AgentPendingPermissionStatus status,
        string summary)
        => !string.IsNullOrWhiteSpace(request.ClaimToken)
           && _store.CompleteClaimedPermissionRequest(
               request.SessionId,
               request.RequestId,
               request.ClaimToken,
               status,
               summary);

    internal AgentRunCheckpointRecord? ResumeClaimedRequest(
        AgentPendingPermissionRequestRecord request,
        long expectedEpoch)
        => _store.ResumeClaimedPermissionRequest(request, expectedEpoch);

    internal bool CommitApprovedExecution(
        AgentPendingPermissionRequestRecord request,
        IReadOnlyList<AgentPermissionActionDescriptor> actions,
        bool approveForSession = false,
        AgentPermissionRequest? currentPermissionRequest = null)
    {
        lock (_policySyncRoot)
        {
            if (string.IsNullOrWhiteSpace(request.ClaimToken)
                || EvaluateCore(request.SessionId, CreatePermissionRequest(request), actions).Decision
                    == AgentPermissionDecision.Deny
                || currentPermissionRequest is not null
                    && EvaluateCore(request.SessionId, currentPermissionRequest, actions).Decision
                    == AgentPermissionDecision.Deny)
            {
                return false;
            }

            var approval = approveForSession
                           && !string.IsNullOrWhiteSpace(request.ActionId)
                           && !string.IsNullOrWhiteSpace(request.BoundaryId)
                ? new AgentSessionPermissionApproval(
                    Guid.NewGuid().ToString("N"),
                    request.SessionId,
                    request.ActionId.Trim(),
                    AgentPermissionMatcherKind.ActionId,
                    request.BoundaryId.Trim(),
                    DateTimeOffset.UtcNow)
                : null;
            return _store.CommitClaimedPermissionApproval(
                request.SessionId,
                request.RequestId,
                request.ClaimToken,
                approval);
        }
    }

    internal AgentCheckpointPersistenceResult? FinalizeClaimedRequest(
        AgentPendingPermissionRequestRecord request,
        AgentPendingPermissionStatus status,
        AgentRunStatus runStatus,
        string summary)
        => _store.FinalizeClaimedPermissionRequest(request, status, runStatus, summary);

    internal AgentPermissionExpirationResult ExpireActiveRequest(
        Guid sessionId,
        string requestId,
        string summary)
        => _store.ExpireActivePermissionRequest(sessionId, requestId, summary);

    public async Task<AgentPermissionEvaluation> EvaluateAsync(
        Guid? sessionId,
        AgentPermissionRequest request,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentPermissionActionDescriptor> actions = string.IsNullOrWhiteSpace(request.ActionId)
            ? []
            : await ListActionsAsync(cancellationToken).ConfigureAwait(false);
        lock (_policySyncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return EvaluateCore(sessionId, request, actions);
        }
    }

    private AgentPermissionEvaluation EvaluateCore(
        Guid? sessionId,
        AgentPermissionRequest request,
        IReadOnlyList<AgentPermissionActionDescriptor> actions)
    {
        if (string.IsNullOrWhiteSpace(request.ActionId))
        {
            return new AgentPermissionEvaluation(
                AgentPermissionDecision.Deny,
                "Permission request action id is missing.")
            {
                Source = AgentPermissionDecisionSource.UnknownBoundary,
            };
        }

        var boundaryId = string.IsNullOrWhiteSpace(request.BoundaryId)
            ? AgentPermissionBoundaryIds.Unknown
            : request.BoundaryId;

        var action = actions.FirstOrDefault(action => string.Equals(action.ActionId, request.ActionId, StringComparison.OrdinalIgnoreCase));
        var boundary = action?.Boundaries.FirstOrDefault(item => string.Equals(item.BoundaryId, boundaryId, StringComparison.OrdinalIgnoreCase));
        if (action is null || boundary is null)
        {
            return new AgentPermissionEvaluation(
                AgentPermissionDecision.Ask,
                $"Unknown permission boundary '{request.ActionId}:{boundaryId}'.")
            {
                Source = AgentPermissionDecisionSource.UnknownBoundary,
            };
        }

        var permissionOverride = _store.ListPermissionOverrides()
            .FirstOrDefault(item => string.Equals(item.ActionId, request.ActionId, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(item.BoundaryId, boundaryId, StringComparison.OrdinalIgnoreCase));
        var decision = permissionOverride?.Decision ?? boundary.DefaultDecision;

        if (decision == AgentPermissionDecision.Ask && sessionId is { } resolvedSessionId && resolvedSessionId != Guid.Empty)
        {
            if (FindSessionApprovalInHierarchy(resolvedSessionId, request, boundaryId) is { } approval)
            {
                return new AgentPermissionEvaluation(
                    AgentPermissionDecision.Allow,
                    "Allowed by session-scoped approval.",
                    permissionOverride)
                {
                    BaseDecision = decision,
                    Source = AgentPermissionDecisionSource.SessionApproval,
                    SourceSessionId = approval.SessionId,
                };
            }

            var unrestrictedSessionId = FindUnrestrictedSessionInHierarchy(resolvedSessionId);
            if (unrestrictedSessionId is not null)
            {
                var unrestrictedReason = unrestrictedSessionId == resolvedSessionId
                    ? "Allowed by session Unrestricted Mode."
                    : "Allowed by inherited Unrestricted Mode from parent session.";
                return new AgentPermissionEvaluation(
                    AgentPermissionDecision.Allow,
                    unrestrictedReason,
                    permissionOverride)
                {
                    BaseDecision = decision,
                    Source = AgentPermissionDecisionSource.UnrestrictedMode,
                    SourceSessionId = unrestrictedSessionId,
                };
            }
        }

        var reason = permissionOverride is null
            ? $"Using default decision for '{request.ActionId}' in '{boundaryId}'."
            : $"Using configured decision for '{request.ActionId}' in '{boundaryId}'.";
        return new AgentPermissionEvaluation(decision, reason, permissionOverride)
        {
            BaseDecision = decision,
            Source = permissionOverride is null
                ? AgentPermissionDecisionSource.PackageDefault
                : AgentPermissionDecisionSource.ConfiguredOverride,
        };
    }

    private static AgentPermissionRequest CreatePermissionRequest(
        AgentPendingPermissionRequestRecord request)
        => new(
            request.ActionId,
            request.BoundaryId,
            request.Summary,
            request.ToolId,
            request.Command,
            request.Path,
            request.WorkspaceId,
            request.BindingId,
            request.ResourceDisplayName,
            request.ResourceReference,
            request.IsMutation)
        {
            ResourceClaims = request.ResourceClaims,
        };

    private AgentSessionPermissionApproval? FindSessionApprovalInHierarchy(Guid sessionId, AgentPermissionRequest request, string boundaryId)
    {
        foreach (var id in EnumerateSessionHierarchy(sessionId))
        {
            var approval = _store.ListSessionPermissionApprovals(id)
                .FirstOrDefault(item => string.Equals(item.ActionId, request.ActionId, StringComparison.OrdinalIgnoreCase)
                                        && IsApprovalMatch(item, request, boundaryId));
            if (approval is not null)
            {
                return approval;
            }
        }

        return null;
    }

    private Guid? FindUnrestrictedSessionInHierarchy(Guid sessionId)
    {
        foreach (var id in EnumerateSessionHierarchy(sessionId))
        {
            // Respect an explicit choice from an older installation until the
            // user saves the new Agent-wide setting.
            if (_store.GetExplicitSessionMode(id) is { } enabled)
            {
                return enabled ? id : null;
            }
        }

        return _store.GetSessionPermissionState(Guid.Empty).IsUnrestrictedModeEnabled ? sessionId : null;
    }

    private IEnumerable<Guid> EnumerateSessionHierarchy(Guid sessionId)
    {
        var visited = new HashSet<Guid>();
        Guid? currentSessionId = sessionId;

        while (currentSessionId is { } id && visited.Add(id))
        {
            yield return id;

            var session = _store.GetSession(id);
            currentSessionId = session?.ParentSessionId
                               ?? (session?.RootSessionId is { } rootSessionId && rootSessionId != id ? rootSessionId : null);
        }
    }

    private static bool IsApprovalMatch(AgentSessionPermissionApproval approval, AgentPermissionRequest request, string boundaryId)
        => approval.MatcherKind switch
        {
            AgentPermissionMatcherKind.ActionId => string.Equals(approval.Pattern, boundaryId, StringComparison.OrdinalIgnoreCase),
            AgentPermissionMatcherKind.ToolId => !string.IsNullOrWhiteSpace(request.ToolId) && string.Equals(approval.Pattern, request.ToolId, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
}
