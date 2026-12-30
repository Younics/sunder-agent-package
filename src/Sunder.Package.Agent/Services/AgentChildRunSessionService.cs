using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Services;

public sealed class AgentChildRunSessionService(
    AgentSessionService sessionService,
    AgentProfileService profileService)
{
    private readonly AgentSessionService _sessionService = sessionService;
    private readonly AgentProfileService _profileService = profileService;

    internal bool HasCurrentWorkspaceChild(AgentChildRunRequest request)
        => WorkspaceProfileId.IsChild(request.ChildProfile.ProfileId)
            && WorkspaceProfileId.Allows(request.ChildProfile.ProfileId, request.WorkspaceId)
            && _sessionService.GetSession(request.ParentSessionId)?.WorkspaceId == request.WorkspaceId
            && _sessionService.Store.CurrentWorkspaceChild(request.ChildProfile.ProfileId);

    internal AgentChildRunResult AdmitChild(AgentChildRunRequest request, int slot, bool background = false)
    {
        var (child, admission) = _sessionService.Store.StageChildAdmission(request, slot, background);
        if (!admission.IsExisting)
        {
            _profileService.NotifyProfileImported(admission.Run.ProfileId);
            _sessionService.PublishCommittedSessionChanged(child.SessionId);
        }
        var summary = background ? $"Background child recorded. steer_run_id: {admission.Run.Key.RunId:D}" : "Child work recorded.";
        return new(child.SessionId, AgentRunStatus.Idle, summary, null, child.Title);
    }

    internal AgentChildRunResult SteerChild(AgentChildRunRequest request)
    {
        var result = _sessionService.Store.SteerChild(request);
        if (result.Status == AgentRunStatus.Running)
            _sessionService.PublishCommittedSessionChanged(result.SessionId);
        return result;
    }

    internal AgentChildRunSessionContext PrepareChildSession(AgentChildRunRequest request)
    {
        var parentSession = _sessionService.GetSession(request.ParentSessionId);
        if (parentSession is null || !string.Equals(parentSession.WorkspaceId, request.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            throw new AgentUserTurnAdmissionException("The parent session is unavailable for this request.");
        var reusable = ResolveChildSession(parentSession, request);
        if (reusable is not null && reusable.WorkspaceId != parentSession.WorkspaceId)
            throw new AgentUserTurnAdmissionException("The child session does not belong to this workspace.");
        var childProfile = request.ChildProfile with
        {
            IsInternal = true,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
        _profileService.SaveRuntimeProfile(childProfile);

        var childSession = reusable
                           ?? _sessionService.CreateSession(
                               string.IsNullOrWhiteSpace(request.Title) ? childProfile.DisplayName : request.Title.Trim(),
                               parentSessionId: parentSession.SessionId,
                               rootSessionId: parentSession.RootSessionId ?? parentSession.SessionId,
                               parentRunId: request.ParentRunId,
                                parentRunRevision: request.ParentRunRevision,
                                parentToolCallId: request.ParentToolCallId,
                                taskId: NormalizeTaskId(request.TaskId),
                                profileId: childProfile.ProfileId,
                                behaviorLoopId: childProfile.BehaviorLoopId,
                                agentKind: request.AgentKind,
                                workspaceId: parentSession.WorkspaceId);
        if (childSession.ParentRunId != request.ParentRunId
            || childSession.ParentRunRevision != request.ParentRunRevision
            || !string.Equals(childSession.ParentToolCallId, request.ParentToolCallId, StringComparison.Ordinal))
        {
            childSession = childSession with
            {
                ParentRunId = request.ParentRunId,
                ParentRunRevision = request.ParentRunRevision,
                ParentToolCallId = request.ParentToolCallId,
                ProfileId = childProfile.ProfileId,
                BehaviorLoopId = childProfile.BehaviorLoopId,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            _sessionService.UpdateSession(childSession);
        }

        return new AgentChildRunSessionContext(childSession, childProfile);
    }

    internal AgentChildRunResult BuildResult(AgentSessionRecord childSession, AgentRunCheckpointRecord checkpoint)
    {
        if (checkpoint.SessionId != childSession.SessionId)
        {
            throw new InvalidOperationException(
                "The child run checkpoint belongs to a different session.");
        }

        return new(
            childSession.SessionId,
            checkpoint.Status,
            checkpoint.Summary ?? checkpoint.Status.ToString(),
            _sessionService.Store.ReadAssistantText(childSession.SessionId, checkpoint.RunRevision),
            childSession.Title);
    }

    private AgentSessionRecord? ResolveChildSession(AgentSessionRecord parentSession, AgentChildRunRequest request)
    {
        var taskId = NormalizeTaskId(request.TaskId);
        if (taskId is null)
        {
            return null;
        }

        return _sessionService.ListSessions()
            .FirstOrDefault(session => session.ParentSessionId == parentSession.SessionId
                                       && string.Equals(session.TaskId, taskId, StringComparison.OrdinalIgnoreCase)
                                       && string.Equals(
                                           session.ProfileId,
                                           request.ChildProfile.ProfileId,
                                           StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeTaskId(string? taskId)
        => string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
}

internal sealed record AgentChildRunSessionContext(
    AgentSessionRecord ChildSession,
    AgentProfileRecord ChildProfile);
