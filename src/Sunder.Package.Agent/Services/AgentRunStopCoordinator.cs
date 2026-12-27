using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Services;

public sealed class AgentRunStopCoordinator(
    AgentSessionService sessionService,
    AgentPermissionService permissionService,
    AgentMemoryCoordinator memoryCoordinator,
    AgentActiveRunRegistry activeRunRegistry,
    AgentProfileService profileService,
    AgentSessionTransitionGate? transitionGate = null,
    AgentRunShellCommands? shellCommands = null)
{
    private readonly AgentSessionService _sessionService = sessionService;
    private readonly AgentPermissionService _permissionService = permissionService;
    private readonly AgentMemoryCoordinator _memoryCoordinator = memoryCoordinator;
    private readonly AgentActiveRunRegistry _activeRunRegistry = activeRunRegistry;
    private readonly AgentProfileService _profileService = profileService;
    private readonly AgentSessionTransitionGate _transitionGate =
        transitionGate ?? AgentSessionTransitionGate.Shared;

    internal async ValueTask<AgentSubmissionStatus?> CancelPackageSubmissionAsync(string caller, Guid requestId,
        CancellationToken cancellationToken)
    {
        var store = _sessionService.Store;
        var receipt = store.GetPackageSubmissionStatus(caller, requestId);
        if (receipt is null) return null;
        using var gate = await _transitionGate.EnterAsync(receipt.SessionId, cancellationToken).ConfigureAwait(false);
        if (store.CancelPendingPackageInput(caller, requestId))
        {
            _sessionService.PublishCommittedSessionChanged(receipt.SessionId);
        }
        else
        {
            // Promotion can win the pending-row update. Only a queue receipt owns
            // a run; a delivered steer must never cancel its human recipient.
            receipt = store.GetPackageSubmissionStatus(caller, requestId);
            if (receipt is { Mode: AgentSubmissionMode.Queue, RunId: { } runId, RunRevision: { } revision }
                && receipt.State != AgentSubmissionState.Retired
                && _sessionService.GetRun(runId) is { FinishedAtUtc: null } run
                && run.Key == new AgentDurableRunKey(runId, receipt.SessionId, revision))
            {
                var active = _activeRunRegistry.GetCurrent(receipt.SessionId, runId, revision);
                var lease = active?.DurableLease is { } activeLease && activeLease.Epoch == run.Epoch
                    ? activeLease
                    : new AgentDurableRunLease(run);
                var stopped = _sessionService.TryStopRun(lease,
                    "Run cancelled by the submitting package.", cancelSessionInputs: false);
                if (stopped is not null)
                {
                    _activeRunRegistry.TryCleanupCurrent(receipt.SessionId, runId, revision);
                    active?.RequestCancellation();
                    _activeRunRegistry.CancelEndedChildren(stopped.EndedChildren);
                }
            }
        }
        return store.GetPackageSubmissionStatus(caller, requestId);
    }

    public async Task<AgentRunCheckpointRecord?> StopAsync(Guid sessionId)
    {
        var sessions = ResolveSessionTree(sessionId);
        if (sessions.Count == 0)
        {
            return _sessionService.GetLatestCheckpoint(sessionId);
        }

        AgentRunCheckpointRecord? requestedCheckpoint = null;
        using var commands = shellCommands is null ? null : new AgentRunShellCommands.StopBatch(shellCommands);
        foreach (var session in sessions)
        {
            AgentActiveRunHandle? activeRun;
            AgentRunCheckpointRecord? latest;
            AgentRunCheckpointRecord? checkpoint;
            using (await _transitionGate.EnterAsync(session.SessionId).ConfigureAwait(false))
            {
                // Stop also applies between two runs. A dispatcher that promoted
                // before this write is visible to the subsequent run lookup.
                var cancelledInputs = _sessionService.Store.CancelPendingInputs(session.SessionId);
                activeRun = _activeRunRegistry.GetCurrent(session.SessionId);
                latest = _sessionService.GetLatestCheckpoint(session.SessionId);
                checkpoint = TrySaveStoppedCheckpoint(
                    session,
                    latest,
                    activeRun,
                    session.SessionId == sessionId);
                // A provider that observes retirement may record Interrupted.
                // Commit Stop first, then retire only the handle we observed.
                if (activeRun is not null)
                {
                    _activeRunRegistry.TryCleanupCurrent(session.SessionId, activeRun.RunId, activeRun.RunRevision);
                    activeRun.RequestCancellation();
                }
                if (commands is not null)
                    await commands.MarkStoppingAsync(session.SessionId).ConfigureAwait(false);
                if (cancelledInputs && checkpoint is null)
                {
                    _sessionService.PublishCommittedSessionChanged(session.SessionId);
                }
            }

            if (checkpoint is not null)
            {
                if (activeRun is not null)
                {
                    await PublishRunStoppedAsync(session, activeRun, checkpoint).ConfigureAwait(false);
                }
            }

            if (session.SessionId == sessionId)
            {
                requestedCheckpoint = checkpoint ?? latest;
            }
        }

        if (commands is not null)
            await commands.CancelAsync().ConfigureAwait(false);
        return requestedCheckpoint ?? _sessionService.GetLatestCheckpoint(sessionId);
    }

    private IReadOnlyList<AgentSessionRecord> ResolveSessionTree(Guid sessionId)
    {
        var rootSession = _sessionService.GetSession(sessionId);
        if (rootSession is null)
        {
            return [];
        }

        var sessions = _sessionService.ListSessions();
        var descendantsByParent = sessions
            .Where(session => session.ParentSessionId is not null)
            .GroupBy(session => session.ParentSessionId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var ordered = new List<AgentSessionRecord> { rootSession };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootSession.SessionId);
        while (queue.Count > 0)
        {
            var parentId = queue.Dequeue();
            if (!descendantsByParent.TryGetValue(parentId, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                ordered.Add(child);
                queue.Enqueue(child.SessionId);
            }
        }

        return ordered;
    }

    private AgentRunCheckpointRecord? TrySaveStoppedCheckpoint(
        AgentSessionRecord session,
        AgentRunCheckpointRecord? latest,
        AgentActiveRunHandle? activeRun,
        bool isRequestedSession)
    {
        var durableRun = _sessionService.GetLatestRun(session.SessionId);
        if (durableRun?.FinishedAtUtc is not null
            || durableRun is null
               && latest is not null
               && latest.Status is not (AgentRunStatus.Running or AgentRunStatus.WaitingForApproval))
        {
            return null;
        }

        var runRevision = durableRun?.Key.RunRevision ?? latest?.RunRevision ?? activeRun?.RunRevision;
        if (runRevision is null)
        {
            return null;
        }

        var summary = isRequestedSession
            ? "Run stopped by the user before provider execution completed."
            : "Subsession stopped because the parent session was stopped.";
        if (durableRun is not null)
        {
            var lease = activeRun?.DurableLease is { } activeLease
                         && activeLease.Key == durableRun.Key
                         && durableRun.Status != Models.AgentDurableRunStatus.AnswerReady
                ? activeLease
                : new Sunder.Package.Agent.Models.AgentDurableRunLease(durableRun);
            var stopped = _sessionService.TryStopRun(lease, summary);
            if (stopped is not null)
                _activeRunRegistry.CancelEndedChildren(stopped.EndedChildren);
            return stopped?.Checkpoint ?? _sessionService.GetLatestCheckpoint(session.SessionId);
        }

        var checkpoint = _sessionService.SaveCheckpoint(
            session.SessionId,
            runRevision.Value,
            AgentRunStatus.Stopped,
            summary);
        foreach (var request in _permissionService.ListPendingRequests(session.SessionId))
        {
            var expiration = _permissionService.ExpireActiveRequest(
                session.SessionId,
                request.RequestId,
                "Permission request expired because the run was stopped.");
            if (expiration.Finalization is not null)
            {
                _sessionService.PublishCommittedCheckpoint(expiration.Finalization);
            }
            else if (expiration.Changed)
            {
                _sessionService.PublishCommittedSessionChanged(session.SessionId);
            }
        }

        return checkpoint;
    }

    private async Task PublishRunStoppedAsync(
        AgentSessionRecord session,
        AgentActiveRunHandle activeRun,
        AgentRunCheckpointRecord stoppedCheckpoint)
    {
        var profile = WorkspaceProfileId.Allows(activeRun.ProfileId, session.WorkspaceId)
            ? ResolveProfile(activeRun.ProfileId) : null;
        if (profile is null)
        {
            return;
        }

        await _memoryCoordinator.PublishLifecycleEventAsync(
            AgentLifecycleEventKind.RunStopped,
            session,
            profile,
            activeRun.RunId,
            activeRun.RunRevision,
            AgentRunStatus.Stopped,
            activeRun.StartedAtUtc,
            activeRun.UserMessage,
            checkpoint: stoppedCheckpoint,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
    }

    private AgentProfileRecord? ResolveProfile(string? profileId)
        => string.IsNullOrWhiteSpace(profileId)
            ? null
            : _profileService.GetProfile(profileId);
}
