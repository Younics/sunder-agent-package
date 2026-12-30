using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentSessionService
{
    internal async Task CompleteActiveRunAsync(
        AgentActiveRunRegistry registry, Guid sessionId, AgentActiveRunHandle handle)
    {
        // A callback may need to observe completion before it can return. The
        // execution owner still holds the source until all callbacks finish.
        var callbacks = handle.Cancellation.Close();
        registry.Complete(sessionId, handle.RunId, handle.RunRevision);
        try { await callbacks.ConfigureAwait(false); }
        catch (AggregateException error) when (!AgentServiceExceptionPolicy.IsFatal(error))
        {
            // Explicit Stop reports callback failures after handling its tickets.
        }
        if (GetRun(handle.RunId)?.Status == AgentDurableRunStatus.WaitingForApproval)
            PublishCommittedSessionChanged(sessionId);
    }

    public AgentTurnRecord AppendTextTurn(Guid sessionId, AgentMessageRole role, string content)
    {
        var turn = _store.AppendTextTurn(sessionId, role, content);
        NotifyTurnAndSessionChanged(sessionId, turn);
        return turn;
    }

    internal AgentTurnRecord WriteRunNotice(AgentDurableRunLease lease, string text, AgentTurnRecord? draft)
    {
        if (draft is null)
            return AppendTextTurn(lease, AgentMessageRole.Assistant, text, runNotice: true);
        UpdateTextTurn(lease, draft.TurnId, text, runNotice: true);
        return CompleteTextTurn(lease, draft.TurnId);
    }

    internal AgentTurnRecord AppendTextTurn(
        AgentDurableRunLease lease,
        AgentMessageRole role,
        string content,
        bool runNotice = false)
    {
        AgentTurnRecord? turn;
        lock (lease.SyncRoot)
        {
            turn = _store.TryAppendTextTurn(lease.Key, lease.Epoch, role, content, runNotice);
            if (turn is not null)
            {
                EnqueueLeaseNotification(
                    lease,
                    () => NotifyTurnAndSessionChanged(lease.Key.SessionId, turn));
            }
        }

        if (turn is null)
        {
            throw new AgentRunTranscriptWriteRejectedException();
        }

        DrainLeaseNotifications(lease);
        return turn;
    }

    public AgentTurnRecord AppendUserTurn(
        Guid sessionId,
        AgentMessageRole role,
        string content,
        IReadOnlyList<AgentStoredAttachment> attachments)
    {
        var turn = _store.AppendUserTurn(sessionId, role, content, attachments);
        NotifyTurnAndSessionChanged(sessionId, turn);
        return turn;
    }

    public async Task<AgentTranscriptRollbackResult> RollbackTranscriptAsync(Guid sessionId, Guid anchorTurnId, CancellationToken cancellationToken = default)
    {
        var cleaners = await SnapshotSessionDataCleanersAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var result = _store.RollbackTranscript(
            sessionId,
            anchorTurnId,
            cleaners);
        // A rollback without replacement can remove a pending permission without
        // admitting another run. Keep suspensions on earlier turns intact.
        await PreparedTools.ReleaseSuspensionsAsync(item =>
            item.Run.SessionId == sessionId && result.DeletedTurnIds.Contains(item.UserTurnId)
            || result.DeletedChildRuns.Contains(item.Run)).ConfigureAwait(false);
        NotifyTranscriptResetAndSessionChanged(sessionId);
        foreach (var deletedSessionId in result.DeletedSessionIds)
        {
            NotifySessionChanged(deletedSessionId);
        }
        if (result.DeletedSessionIds.Count > 0)
        {
            await DispatchPendingSessionCleanupAsync().ConfigureAwait(false);
        }
        return result;
    }
}
