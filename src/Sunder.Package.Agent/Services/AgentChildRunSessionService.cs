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
        var parentSession = _sessionService.GetSession(request.ParentSessionId)
            ?? throw new InvalidOperationException($"Parent session '{request.ParentSessionId}' was not found.");
        var childProfile = request.ChildProfile with
        {
            IsInternal = true,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
        _profileService.SaveRuntimeProfile(childProfile);

        var childSession = ResolveChildSession(parentSession, request)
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
            || !string.Equals(childSession.ParentToolCallId, request.ParentToolCallId, StringComparison.Ordinal)
            || !string.Equals(childSession.WorkspaceId, parentSession.WorkspaceId, StringComparison.OrdinalIgnoreCase))
        {
            childSession = childSession with
            {
                ParentRunId = request.ParentRunId,
                ParentRunRevision = request.ParentRunRevision,
                ParentToolCallId = request.ParentToolCallId,
                ProfileId = childProfile.ProfileId,
                BehaviorLoopId = childProfile.BehaviorLoopId,
                WorkspaceId = parentSession.WorkspaceId,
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
            RenderLastAssistantText(childSession.SessionId, checkpoint.RunRevision),
            childSession.Title);
    }

    internal string? RenderLastAssistantText(Guid sessionId, long? revision = null)
        => _sessionService.ListTurns(sessionId)
            .Where(turn => turn.Role == AgentMessageRole.Assistant && turn.Kind == AgentTurnKind.Message
                && (revision is null || turn.RunRevision == revision) && !AgentTranscriptNotice.IsNotice(turn))
            .OrderByDescending(turn => turn.CreatedAtUtc)
            .ThenByDescending(turn => turn.TurnId)
            .Select(turn => string.Join("\n\n", turn.Items
                .Where(item => item.Kind == AgentTurnItemKind.Text && !string.IsNullOrWhiteSpace(item.TextContent))
                .Select(item => item.TextContent!.Trim())))
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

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
