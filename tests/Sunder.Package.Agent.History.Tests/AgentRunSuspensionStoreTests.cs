using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentRunSuspensionStoreTests
{
    [Fact]
    public void ContinuationToken_IsConsumedOnlyOnce()
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, run, userTurnId) = CreateRunningRun(scope, "single use");
        var suspended = Assert.IsType<AgentRunSuspensionResult>(store.SuspendRun(
            run.Key,
            new AgentPermissionRunSuspension("request-1", "call-1", userTurnId),
            "Waiting for permission."));

        var resumed = store.ConsumeRunContinuation(
            run.Key,
            suspended.ContinuationToken,
            AgentRunSuspensionKind.Permission,
            "Permission approved.");
        var replayed = store.ConsumeRunContinuation(
            run.Key,
            suspended.ContinuationToken,
            AgentRunSuspensionKind.Permission,
            "Replay.");

        Assert.NotNull(resumed);
        Assert.Null(replayed);
        var persisted = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        Assert.Equal(AgentDurableRunStatus.Running, persisted.Status);
        Assert.Null(persisted.Suspension);
        Assert.Null(persisted.ContinuationToken);
    }

    [Fact]
    public void ChildJoin_RejectsStaleParentRevisionAndChangedRunId()
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, run, userTurnId) = CreateRunningRun(scope, "stale parent");
        var (epoch, token, task, approval) = SuspendChildJoin(store, run, userTurnId);

        var staleRevision = store.CompleteChildJoinTask(
            run.Key with { RunRevision = run.Key.RunRevision + 1 },
            epoch, token, task, approval);
        var changedRun = store.CompleteChildJoinTask(
            run.Key with { RunId = Guid.NewGuid() },
            epoch, token, task, approval);

        Assert.Equal(AgentChildJoinTransitionOutcome.Rejected, staleRevision.Outcome);
        Assert.Equal(AgentChildJoinTransitionOutcome.Rejected, changedRun.Outcome);
        Assert.IsType<AgentChildJoinRunSuspension>(store.GetRun(run.Key.RunId)?.Suspension);
    }

    [Fact]
    public void ChildJoin_RejectsRunSupersededByNewerRevision()
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, run, userTurnId) = CreateRunningRun(scope, "superseded parent");
        var (epoch, token, task, approval) = SuspendChildJoin(store, run, userTurnId);
        _ = store.ReserveRun(run.Key.SessionId, "profile", "newer message");

        var transition = store.CompleteChildJoinTask(run.Key, epoch, token, task, approval);

        Assert.Equal(AgentChildJoinTransitionOutcome.Rejected, transition.Outcome);
        Assert.Equal(AgentDurableRunStatus.WaitingForApproval, store.GetRun(run.Key.RunId)?.Status);
    }

    [Theory]
    [InlineData(AgentRunStatus.Failed)]
    [InlineData(AgentRunStatus.Stopped)]
    public void ChildJoin_TerminalChildOutcomeCompletesJoinAndResumesParent(AgentRunStatus childStatus)
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, run, userTurnId) = CreateRunningRun(scope, childStatus.ToString());
        var (epoch, token, task, approval) = SuspendChildJoin(store, run, userTurnId, childStatus);

        var transition = store.CompleteChildJoinTask(run.Key, epoch, token, task, approval);

        Assert.True(transition.IsReady);
        var result = Assert.Single(transition.Suspension!.CompletedTasks);
        Assert.Equal(childStatus, result.Status);
        Assert.Equal(approval.Checkpoint.Summary, result.Summary);
        Assert.Equal(approval.Checkpoint.RunRevision, result.ChildRunRevision);
        Assert.Equal(AgentDurableRunStatus.WaitingForApproval, store.GetRun(run.Key.RunId)?.Status);
        Assert.Equal(AgentParentContinuationWorkStatus.Ready, transition.Work?.Status);
    }

    [Fact]
    public void ChildJoin_FinalContinuationIsRecoverableBeforeTokenConsumption()
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, run, userTurnId) = CreateRunningRun(scope, "recoverable parent");
        var (epoch, token, task, approval) = SuspendChildJoin(store, run, userTurnId);
        var ready = store.CompleteChildJoinTask(run.Key, epoch, token, task, approval);
        Assert.True(ready.IsReady);

        var restarted = new AgentLocalStore(scope.Context);
        var work = Assert.Single(restarted.ListDispatchableParentContinuationWork());
        var waitingRun = Assert.IsType<AgentDurableRunRecord>(restarted.GetRun(run.Key.RunId));
        var dispatch = restarted.TryClaimParentContinuationWork(
            work.WorkId,
            run.Key,
            waitingRun.Epoch,
            token);

        Assert.NotNull(dispatch);
        Assert.Equal(AgentParentContinuationWorkStatus.Dispatching, dispatch!.Work.Status);
        Assert.Equal(AgentDurableRunStatus.Running, restarted.GetRun(run.Key.RunId)?.Status);
        Assert.Null(restarted.GetRun(run.Key.RunId)?.ContinuationToken);
    }

    [Fact]
    public void ParentContinuationClaim_RejectsNewerRunRevision()
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, run, userTurnId) = CreateRunningRun(scope, "stale dispatch");
        var (epoch, token, task, approval) = SuspendChildJoin(store, run, userTurnId);
        var ready = store.CompleteChildJoinTask(run.Key, epoch, token, task, approval);
        var waitingRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        _ = store.ReserveRun(run.Key.SessionId, "profile", "newer message");

        var dispatch = store.TryClaimParentContinuationWork(
            ready.Work!.WorkId,
            run.Key,
            waitingRun.Epoch,
            token);

        Assert.Null(dispatch);
        Assert.Equal(AgentDurableRunStatus.WaitingForApproval, store.GetRun(run.Key.RunId)?.Status);
        Assert.Equal(
            AgentParentContinuationWorkStatus.Ready,
            Assert.Single(store.ListDispatchableParentContinuationWork()).Status);
    }

    [Fact]
    public void ParentContinuationRejectedQueue_RemainsDurablyDispatchableAcrossRecovery()
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, dispatch) = ClaimParentContinuation(scope);

        Assert.True(store.RecordParentContinuationRetryPending(
            dispatch.Work.WorkId,
            "Background queue rejected dispatch."));

        var restarted = new AgentLocalStore(scope.Context);
        restarted.RecoverRuntimeState();
        var recoveredWork = Assert.Single(restarted.ListDispatchableParentContinuationWork());
        Assert.Equal(AgentParentContinuationWorkStatus.Dispatching, recoveredWork.Status);
        Assert.Null(recoveredWork.ExecutionStartedAtUtc);
        Assert.Equal(AgentDurableRunStatus.Running, restarted.GetRun(dispatch.Run.Key.RunId)?.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParentContinuationRecovery_AfterExecutionStartPreservesConfirmedOutcome(bool committedResponse)
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, dispatch) = ClaimParentContinuation(scope);
        var run = dispatch.Run;
        Assert.True(store.MarkParentContinuationExecutionStarted(dispatch.Work.WorkId));
        if (committedResponse)
            Assert.NotNull(store.TryTransitionRun(run.Key, run.Epoch, AgentRunStatus.Completed, "Response saved."));

        var restarted = new AgentLocalStore(scope.Context);
        restarted.RecoverRuntimeState();

        Assert.Empty(restarted.ListDispatchableParentContinuationWork());
        Assert.Equal(committedResponse ? AgentRunStatus.Completed : AgentRunStatus.Failed,
            restarted.GetLatestCheckpoint(run.Key.SessionId)?.Status);
        Assert.Equal(committedResponse ? "Completed" : "Failed", ReadWorkStatus(restarted, dispatch.Work.WorkId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParentContinuationRecovery_KeepsTheNextSuspension(bool permission)
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, dispatch) = ClaimParentContinuation(scope);
        Assert.True(store.MarkParentContinuationExecutionStarted(dispatch.Work.WorkId));
        var userTurnId = dispatch.Join.UserTurnId;
        AgentRunSuspension next = permission
            ? new AgentPermissionRunSuspension("approval", "next", userTurnId)
            : new AgentChildJoinRunSuspension(userTurnId, "task", "{}",
                [new(Guid.NewGuid(), "next", "Scout", AdmissionSlot: 0, ChildRunRevision: 1)], []);
        var suspended = Assert.IsType<AgentRunSuspensionResult>(
            store.SuspendRun(dispatch.Run.Key, dispatch.Run.Epoch, next, "Waiting again."));

        using var restarted = new AgentLocalStore(scope.Context);
        restarted.RecoverRuntimeState();
        var waiting = Assert.IsType<AgentDurableRunRecord>(restarted.GetRun(dispatch.Run.Key.RunId));
        Assert.Equal(permission ? AgentDurableRunStatus.WaitingForApproval : AgentDurableRunStatus.WaitingForChildren, waiting.Status);
        Assert.Equal(suspended.ContinuationToken, waiting.ContinuationToken);
        Assert.Equal("Completed", ReadWorkStatus(restarted, dispatch.Work.WorkId));
        Assert.Empty(restarted.ListDispatchableParentContinuationWork());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParentContinuationExecutionStart_RequiresTheClaimedRunToStillBeCurrent(bool stop)
    {
        using var scope = RegressionTestPackageScope.Create();
        var (store, dispatch) = ClaimParentContinuation(scope);
        var run = dispatch.Run;
        if (stop)
            Assert.NotNull(store.TryStopRunAndActivePermissions(run.Key, run.Epoch, "User stopped."));
        else
            store.ReserveRun(run.Key.SessionId, "profile", "Newer revision");

        Assert.False(store.MarkParentContinuationExecutionStarted(dispatch.Work.WorkId));
    }

    private static (AgentLocalStore Store, AgentParentContinuationDispatchResult Dispatch) ClaimParentContinuation(
        RegressionTestPackageScope scope)
    {
        var (store, run, userTurnId) = CreateRunningRun(scope, "Continue after the child.");
        var (epoch, token, task, approval) = SuspendChildJoin(store, run, userTurnId);
        var ready = store.CompleteChildJoinTask(run.Key, epoch, token, task, approval);
        var waitingRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        var dispatch = Assert.IsType<AgentParentContinuationDispatchResult>(store.TryClaimParentContinuationWork(
            ready.Work!.WorkId, run.Key, waitingRun.Epoch, token));
        return (store, dispatch);
    }

    private static string ReadWorkStatus(AgentLocalStore store, string workId)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM AgentParentContinuationWork WHERE WorkId = $workId";
        command.Parameters.AddWithValue("$workId", workId);
        return Assert.IsType<string>(command.ExecuteScalar());
    }

    private static (AgentLocalStore Store, AgentDurableRunRecord Run, Guid UserTurnId) CreateRunningRun(
        RegressionTestPackageScope scope,
        string userMessage)
    {
        var store = new AgentLocalStore(scope.Context);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Suspension tests");
        var session = store.CreateSession("Session", workspaceId: workspace.WorkspaceId);
        var run = store.ReserveRun(session.SessionId, "profile", userMessage);
        store.SaveCheckpoint(session.SessionId, run.Key.RunRevision, AgentRunStatus.Running, "Running.");
        return (store, run, Guid.NewGuid());
    }

    private static (long Epoch, string Token, AgentChildJoinTask Task, (string Workspace, AgentRunCheckpointRecord Checkpoint) Approval) SuspendChildJoin(
        AgentLocalStore store,
        AgentDurableRunRecord run,
        Guid userTurnId,
        AgentRunStatus status = AgentRunStatus.Completed)
    {
        var workspace = store.GetSession(run.Key.SessionId)!.WorkspaceId!;
        var child = store.CreateSession("Child", parentSessionId: run.Key.SessionId, parentRunId: run.Key.RunId,
            parentRunRevision: run.Key.RunRevision, parentToolCallId: "call-1", workspaceId: workspace);
        var task = new AgentChildJoinTask(child.SessionId, "call-1", child.Title);
        var suspended = Assert.IsType<AgentRunSuspensionResult>(store.SuspendRun(
            run.Key,
            new AgentChildJoinRunSuspension(userTurnId, "task", "{}", [task], []),
            "Waiting for child."));
        var checkpoint = store.SaveCheckpoint(child.SessionId, 1, status, $"Child {status}.");
        return (store.GetRun(run.Key.RunId)!.Epoch, suspended.ContinuationToken, task, (workspace, checkpoint));
    }
}
