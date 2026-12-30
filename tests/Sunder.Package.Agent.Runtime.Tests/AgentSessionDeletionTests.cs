using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentSessionDeletionTests
{
    [Fact]
    public void DeletionFence_OverlappingLeasesRemainFencedUntilLastLeaseExits()
    {
        var fence = new AgentSessionDeletionFence();
        var sessionId = Guid.NewGuid();
        const string workspaceId = "workspace";
        var session = new AgentSessionRecord(
            sessionId,
            "Session",
            AgentSessionState.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            WorkspaceId: workspaceId);
        using var first = fence.Enter([sessionId], workspaceId);
        var second = fence.Enter([sessionId], workspaceId);

        first.Dispose();

        Assert.True(fence.IsFenced(session));
        Assert.True(fence.IsWorkspaceFenced(workspaceId));

        second.Dispose();

        Assert.False(fence.IsFenced(session));
        Assert.False(fence.IsWorkspaceFenced(workspaceId));
    }

    [Fact]
    public async Task DeleteSession_StopsAndDrainsChildRunBeforeDeletingTree()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateRuntime(scope);
        var workspace = runtime.Workspaces.CreateWorkspace("Delete session workspace");
        var root = runtime.Sessions.CreateSession(
            "Root",
            profileId: "profile",
            workspaceId: workspace.WorkspaceId);
        var child = runtime.Sessions.CreateSession(
            "Child",
            parentSessionId: root.SessionId,
            rootSessionId: root.SessionId,
            profileId: "profile",
            workspaceId: workspace.WorkspaceId);
        var active = StartTrackedRun(runtime, child.SessionId);

        var deletion = runtime.Deletion.DeleteSessionAsync(root.SessionId);
        await WaitUntilAsync(() => active.CancellationTokenSource.IsCancellationRequested);

        Assert.NotNull(runtime.Sessions.GetSession(root.SessionId));
        Assert.NotNull(runtime.Sessions.GetSession(child.SessionId));
        Assert.Equal(AgentDurableRunStatus.Stopped, runtime.Sessions.GetRun(active.RunId)?.Status);

        runtime.ActiveRuns.Complete(child.SessionId, active.RunId, active.RunRevision);
        await deletion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(runtime.Sessions.GetSession(root.SessionId));
        Assert.Null(runtime.Sessions.GetSession(child.SessionId));
        active.CancellationTokenSource.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deletion_DamagedParentLinksStayWithinWorkspaceAndVisitEachSessionOnce(bool deleteWorkspace)
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateRuntime(scope);
        var workspace = runtime.Workspaces.CreateWorkspace("Selected");
        var other = runtime.Workspaces.CreateWorkspace("Other");
        var parent = runtime.Sessions.CreateSession("Parent", workspaceId: workspace.WorkspaceId);
        var child = runtime.Sessions.CreateSession("Child", parentSessionId: parent.SessionId);
        var unrelated = runtime.Sessions.CreateSession("Unrelated", workspaceId: other.WorkspaceId);
        // Simulate damaged persistence below the normal child-admission guard.
        runtime.Sessions.Store.UpdateSession(unrelated with { ParentSessionId = child.SessionId });
        runtime.Sessions.Store.UpdateSession(parent with { ParentSessionId = child.SessionId });
        Assert.Equal(new[] { parent.SessionId, child.SessionId },
            runtime.Sessions.Store.ListSessionTree(parent.SessionId).Select(session => session.SessionId));
        Assert.Equal(new[] { parent.SessionId, child.SessionId }.Order(),
            runtime.Sessions.Store.GetHistorySessionScope(parent.SessionId, includeChildSessions: true).SessionIds.Order());
        if (deleteWorkspace) await runtime.Deletion.DeleteWorkspaceAsync(workspace.WorkspaceId);
        else await runtime.Deletion.DeleteSessionAsync(parent.SessionId);

        Assert.Null(runtime.Sessions.GetSession(parent.SessionId));
        Assert.Null(runtime.Sessions.GetSession(child.SessionId));
        Assert.Equal(other.WorkspaceId, runtime.Sessions.GetSession(unrelated.SessionId)?.WorkspaceId);
    }

    [Fact]
    public async Task DeleteSession_LaterStopFailureCancelsOnlyCommittedRunsAndReleasesFence()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateRuntime(scope);
        var workspace = runtime.Workspaces.CreateWorkspace("Partial deletion");
        var root = runtime.Sessions.CreateSession("Root", workspaceId: workspace.WorkspaceId);
        var child = runtime.Sessions.CreateSession("Child", parentSessionId: root.SessionId,
            rootSessionId: root.SessionId, workspaceId: workspace.WorkspaceId);
        var first = StartTrackedRun(runtime, root.SessionId);
        var second = StartTrackedRun(runtime, child.SessionId);
        using var parentCancellation = first.CancellationTokenSource;
        using var childCancellation = second.CancellationTokenSource;
        using var callback = parentCancellation.Token.Register(() => throw new InvalidOperationException("Cleanup failed."));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = runtime.Sessions.Store.DatabasePath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $$"""
            CREATE TRIGGER RejectChildStop BEFORE UPDATE OF Status ON AgentRuns
            WHEN OLD.RunId = '{{second.RunId}}'
            BEGIN SELECT RAISE(ABORT, 'child stop rejected'); END;
            """;
        command.ExecuteNonQuery();
        var error = await Assert.ThrowsAsync<SqliteException>(() => runtime.Deletion.DeleteSessionAsync(root.SessionId));
        Assert.Contains("child stop rejected", error.Message);
        Assert.Equal(AgentDurableRunStatus.Stopped, runtime.Sessions.GetRun(first.RunId)?.Status);
        Assert.True(parentCancellation.IsCancellationRequested);
        Assert.False(childCancellation.IsCancellationRequested);
        Assert.False(runtime.Fence.IsFenced(root));
        Assert.False(runtime.Fence.IsFenced(child));
        runtime.ActiveRuns.Complete(root.SessionId, first.RunId, first.RunRevision);
        runtime.ActiveRuns.Complete(child.SessionId, second.RunId, second.RunRevision);
    }

    [Fact]
    public async Task DeleteWorkspace_DrainsRunBeforeDeletingWorkspacePersistence()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = CreateRuntime(scope);
        var workspace = runtime.Workspaces.CreateWorkspace("Delete workspace");
        var session = runtime.Sessions.CreateSession(
            "Session",
            profileId: "profile",
            workspaceId: workspace.WorkspaceId);
        var active = StartTrackedRun(runtime, session.SessionId);

        var deletion = runtime.Deletion.DeleteWorkspaceAsync(workspace.WorkspaceId);
        await WaitUntilAsync(() => active.CancellationTokenSource.IsCancellationRequested);

        Assert.NotNull(runtime.Workspaces.GetWorkspace(workspace.WorkspaceId));
        Assert.NotNull(runtime.Sessions.GetSession(session.SessionId));

        runtime.ActiveRuns.Complete(session.SessionId, active.RunId, active.RunRevision);
        await deletion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(runtime.Workspaces.GetWorkspace(workspace.WorkspaceId));
        Assert.Null(runtime.Sessions.GetSession(session.SessionId));
        active.CancellationTokenSource.Dispose();
    }

    private static AgentActiveRunHandle StartTrackedRun(
        DeletionRuntime runtime,
        Guid sessionId)
    {
        var run = runtime.Sessions.ReserveRun(sessionId, "profile", "message");
        var lease = new AgentDurableRunLease(run);
        Assert.NotNull(runtime.Sessions.TryTransitionRun(
            lease,
            AgentRunStatus.Running,
            "Running."));
        var active = new AgentActiveRunHandle(
            run.Key.RunId,
            run.Key.RunRevision,
            run.StartedAtUtc,
            run.ProfileId,
            run.UserMessage,
            new CancellationTokenSource())
        {
            DurableLease = lease,
        };
        Assert.True(runtime.ActiveRuns.Activate(sessionId, active).IsAccepted);
        return active;
    }

    private static DeletionRuntime CreateRuntime(RegressionTestPackageScope scope)
    {
        var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store);
        var workspaces = new AgentWorkspaceService(store, sessionService: sessions);
        var activeRuns = new AgentActiveRunRegistry();
        var transitionGate = new AgentSessionTransitionGate();
        var deletionFence = new AgentSessionDeletionFence();
        return new DeletionRuntime(
            sessions,
            workspaces,
            activeRuns,
            deletionFence,
            new AgentSessionDeletionService(
                sessions,
                workspaces,
                activeRuns,
                transitionGate,
                deletionFence));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for run cancellation.");
            }
            await Task.Delay(10);
        }
    }

    private sealed record DeletionRuntime(
        AgentSessionService Sessions,
        AgentWorkspaceService Workspaces,
        AgentActiveRunRegistry ActiveRuns,
        AgentSessionDeletionFence Fence,
        AgentSessionDeletionService Deletion);
}
