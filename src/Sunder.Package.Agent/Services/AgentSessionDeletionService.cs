using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Storage;

namespace Sunder.Package.Agent.Services;

internal sealed class AgentSessionDeletionService(
    AgentSessionService sessions,
    AgentWorkspaceService workspaces,
    AgentActiveRunRegistry activeRuns,
    AgentSessionTransitionGate transitionGate,
    AgentSessionDeletionFence deletionFence)
{
    internal async Task DeleteSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var tree = sessions.Store.ListSessionTree(sessionId);
        if (tree.Count == 0)
        {
            return;
        }

        await DeleteAsync(
            tree,
            workspaceId: null,
            cleaners => sessions.DeleteSessionRecords(sessionId, cleaners),
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task DeleteWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        var workspaceSessions = sessions.ListSessionsForWorkspace(workspaceId);
        await DeleteAsync(
            workspaceSessions,
            workspaceId,
            cleaners => workspaces.DeleteWorkspaceRecords(workspaceId, cleaners),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteAsync(
        IReadOnlyList<AgentSessionRecord> targetSessions,
        string? workspaceId,
        Func<IReadOnlyList<AgentSessionDataCleanerIdentity>, IReadOnlyList<Guid>> deletePersistence,
        CancellationToken cancellationToken)
    {
        var sessionIds = targetSessions
            .Select(session => session.SessionId)
            .ToHashSet();
        IDisposable? fence = null;
        try
        {
            var cancellations = new AgentActiveRunRegistry.CancellationBatch(activeRuns);
            IReadOnlyList<AgentActiveRunHandle> inFlight;
            await using (var stopped = new AgentPreparedTools.StoppedRuns(sessions.PreparedTools, cancellations))
            {
                var initialGates = await EnterGatesAsync(sessionIds, cancellationToken).ConfigureAwait(false);
                try
                {
                    fence = deletionFence.Enter(sessionIds, workspaceId);
                    inFlight = activeRuns.ListInFlight(sessionIds);
                    foreach (var session in targetSessions)
                        StopLatestRun(session.SessionId, inFlight, stopped);
                    // Include older, still unwinding segments only after the whole
                    // tree is stopped. A partial failure signals committed runs.
                    foreach (var run in inFlight) cancellations.Add(run);
                }
                finally { DisposeGates(initialGates); }
            }

            cancellations.ThrowIfFailed();
            if (inFlight.Count > 0)
            {
                await Task.WhenAll(inFlight.Select(run => run.Completion))
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            var refreshedIds = workspaceId is null
                ? sessions.Store.ListSessionTree(targetSessions[0].SessionId)
                    .Select(session => session.SessionId)
                    .ToHashSet()
                : sessions.ListSessionsForWorkspace(workspaceId)
                    .Select(session => session.SessionId)
                    .ToHashSet();
            var cleaners = await sessions.SnapshotSessionDataCleanersAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<Guid> deletedSessionIds;
            var finalGates = await EnterGatesAsync(refreshedIds, cancellationToken).ConfigureAwait(false);
            try
            {
                var lateRuns = activeRuns.ListInFlight(refreshedIds);
                if (lateRuns.Count > 0)
                {
                    throw new InvalidOperationException(
                        "A session run became active after deletion was fenced.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                deletedSessionIds = deletePersistence(cleaners);
            }
            finally
            {
                DisposeGates(finalGates);
            }
            await sessions.CompleteSessionDeletionAsync(deletedSessionIds).ConfigureAwait(false);
        }
        finally
        {
            fence?.Dispose();
        }
    }

    private void StopLatestRun(
        Guid sessionId,
        IReadOnlyList<AgentActiveRunHandle> inFlight,
        AgentPreparedTools.StoppedRuns stopped)
    {
        var run = sessions.GetLatestRun(sessionId);
        if (run?.FinishedAtUtc is not null || run is null)
        {
            return;
        }

        var active = inFlight.FirstOrDefault(candidate =>
            candidate.RunId == run.Key.RunId
            && candidate.RunRevision == run.Key.RunRevision);
        var lease = active?.DurableLease is { } activeLease && activeLease.Key == run.Key
            ? activeLease
            : new AgentDurableRunLease(run);
        sessions.TryStopRun(lease, "Run stopped because its session is being deleted.", stopped: stopped);
    }

    private async Task<List<IDisposable>> EnterGatesAsync(
        IReadOnlySet<Guid> sessionIds,
        CancellationToken cancellationToken)
    {
        var gates = new List<IDisposable>(sessionIds.Count);
        try
        {
            foreach (var sessionId in sessionIds.Order())
            {
                gates.Add(await transitionGate.EnterAsync(sessionId, cancellationToken).ConfigureAwait(false));
            }
            return gates;
        }
        catch
        {
            DisposeGates(gates);
            throw;
        }
    }

    private static void DisposeGates(IReadOnlyList<IDisposable> gates)
    {
        for (var index = gates.Count - 1; index >= 0; index--)
        {
            gates[index].Dispose();
        }
    }

}
