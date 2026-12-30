using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using static Sunder.Package.Agent.Tests.DurableRunTestScope;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentLocalStoreDurableRunTests
{
    [Fact]
    public void AgentLocalStore_BootstrapsVersionedMigrationsAndAgentRuns()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);

        using var connection = OpenDatabase(store.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Version, Name, Checksum FROM SchemaMigrations ORDER BY Version;";
        using var reader = command.ExecuteReader();
        var migrations = new List<(long Version, string Name, string Checksum)>();
        while (reader.Read())
        {
            migrations.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }

        Assert.Equal(
            [
                ((long)AgentLocalStore.BaselineVersion, AgentLocalStore.BaselineName),
                ((long)AgentLocalStore.InboxVersion, AgentLocalStore.InboxName),
                ((long)AgentLocalStore.SubmissionVersion, AgentLocalStore.SubmissionName),
            ],
            migrations.Select(static migration => (migration.Version, migration.Name)));
        Assert.All(migrations, migration => Assert.Matches("^[0-9a-f]{64}$", migration.Checksum));
    }

    [Fact]
    public void ReopenedInboxPromotesAQueuedMessageOnceWithoutInterruptingTheActiveRun()
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var session = Assert.Single(store.ListSessions());
        var first = store.ReserveRun(session.SessionId, session.ProfileId!, "first");
        store.SetSubmissionGrant(session.SessionId, session.WorkspaceId!, first.ProfileId, "test.caller", false);
        var id = Guid.NewGuid();
        AgentInputReceipt Submit(AgentLocalStore database, string body) =>
            database.SubmitSessionInput("test.caller", id, session.SessionId, first.ProfileId,
                session.WorkspaceId!, AgentInputMode.Queue, first.Key.RunRevision, body);
        var receipt = Submit(store, "follow up");
        using var reopened = new AgentLocalStore(scope.Context);
        Assert.Equal(receipt, Submit(reopened, "follow up"));
        Assert.Empty(reopened.GetInputStatus(session.SessionId)!.PendingMessages!);
        Assert.Throws<AgentUserTurnConflictException>(() => Submit(reopened, "different"));
        Assert.Null(reopened.AdmitNextQueuedInput());
        var active = store.TryTransitionRun(first.Key, first.Epoch, AgentRunStatus.Running, "started")!;
        Assert.NotNull(store.TryTransitionRun(first.Key, active.Run.Epoch, AgentRunStatus.Completed, "finished"));
        var admitted = reopened.AdmitNextQueuedInput();
        Assert.NotNull(admitted);
        Assert.Null(store.AdmitNextQueuedInput());
        Assert.Equal(admitted.Run.Key.RunId, Submit(store, "follow up").RunId);
        Assert.Null(store.GetInputReceipt("other.caller", id));
        Assert.Contains("test.caller", admitted.Run.UserMessage);
    }

    [Fact]
    public async Task PackageRequestsUseExactCallerAndRunAcrossRevocationCancellationAndRestart()
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var session = Assert.Single(store.ListSessions());
        var sessionId = session.SessionId;
        var workspace = session.WorkspaceId!;
        var profile = session.ProfileId!;
        const string a = "example.automation";
        const string b = "example.another";
        var id = Guid.NewGuid();
        AgentInputReceipt Submit(string caller, Guid key, AgentInputMode mode, long revision = 0) =>
            store.SubmitSessionInput(caller, key, sessionId, profile, workspace, mode, revision, $"input {caller}");
        Assert.Throws<AgentSubmissionAccessException>(() => Submit(a, id, AgentInputMode.Queue));
        store.SetSubmissionGrant(sessionId, workspace, profile, a, false);
        store.SetSubmissionGrant(sessionId, workspace, profile, b, false);
        Assert.Throws<AgentSubmissionAccessException>(() => store.SubmitSessionInput(a, id, sessionId, "other", workspace,
            AgentInputMode.Queue, 0, "same session, different profile"));
        Assert.Equal(AgentInputState.Pending, Submit(a, id, AgentInputMode.Queue).State);
        Assert.Null(store.GetPackageSubmissionStatus(b, id));
        Assert.False(store.CancelPendingPackageInput(b, id));
        Assert.Equal(AgentInputState.Pending, Submit(b, id, AgentInputMode.Queue).State);
        Assert.Throws<AgentUserTurnConflictException>(() => store.SubmitSessionInput(a, id, sessionId, profile, workspace,
            AgentInputMode.Queue, 0, "different payload"));

        var sessionService = new AgentSessionService(store);
        var registry = new AgentActiveRunRegistry();
        var stop = new AgentRunStopCoordinator(sessionService, null!, null!, registry, null!);
        var first = store.AdmitNextQueuedInput()!.Run;
        var running = store.TryTransitionRun(first.Key, first.Epoch, AgentRunStatus.Running, "running")!.Run;
        Assert.Throws<AgentSubmissionAccessException>(() => Submit(b, Guid.NewGuid(), AgentInputMode.Steer, first.Key.RunRevision));
        Assert.Throws<AgentSubmissionAccessException>(() => Submit(
            AgentLocalStore.ChildSteerCaller, Guid.NewGuid(), AgentInputMode.Steer, first.Key.RunRevision));
        store.SetSubmissionGrant(sessionId, workspace, profile, b, true);
        var steer = Submit(b, Guid.NewGuid(), AgentInputMode.Steer, first.Key.RunRevision);
        Assert.Single(store.DeliverSteers(running.Key, running.Epoch, completing: false));
        Assert.Equal(AgentSubmissionState.Delivered, (await stop.CancelPackageSubmissionAsync(b, steer.RequestId, default))!.State);
        Assert.Equal(AgentDurableRunStatus.Running, store.GetRun(running.Key.RunId)!.Status);
        var revoked = Submit(b, Guid.NewGuid(), AgentInputMode.Steer, first.Key.RunRevision);
        store.SetSubmissionGrant(sessionId, workspace, profile, b, false);
        Assert.Equal(AgentSubmissionState.Cancelled, store.GetPackageSubmissionStatus(b, revoked.RequestId)!.State);
        Assert.Equal(AgentSubmissionState.Cancelled, (await stop.CancelPackageSubmissionAsync(a, id, default))!.State);
        Assert.Equal(AgentSubmissionState.Pending, store.GetPackageSubmissionStatus(b, id)!.State);

        var second = store.AdmitNextQueuedInput()!.Run;
        running = store.TryTransitionRun(second.Key, second.Epoch, AgentRunStatus.Running, "running")!.Run;
        Assert.Equal(AgentSubmissionState.Cancelled, (await stop.CancelPackageSubmissionAsync(a, id, default))!.State);
        Assert.NotNull(store.TryAppendTextTurn(running.Key, running.Epoch, AgentMessageRole.Assistant, "exact response"));
        Assert.NotNull(store.TryTransitionRun(running.Key, running.Epoch, AgentRunStatus.Completed, "done"));
        store.AppendTextTurn(sessionId, AgentMessageRole.Assistant, "unrelated later response");
        using var reopened = new AgentLocalStore(scope.Context);
        Assert.Equal(new AgentSubmissionStatus(id, sessionId, AgentSubmissionMode.Queue, AgentSubmissionState.Completed,
            second.Key.RunId, second.Key.RunRevision, "exact response"), reopened.GetPackageSubmissionStatus(b, id));
        Assert.NotEqual(id, second.UserTurnId);
        Assert.Equal(AgentRunCommandStatus.Absent, reopened.GetHumanCommandStatus(sessionId, second.UserTurnId!.Value));
        using var connection = OpenDatabase(store.DatabasePath);
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM AgentLifecycleOutbox WHERE SessionId = $session AND EventType = 'UserTurnAdded';";
        check.Parameters.AddWithValue("$session", sessionId.ToString());
        Assert.Equal(0L, check.ExecuteScalar());
        store.DeleteSessionTree(sessionId);
        Assert.Equal(AgentSubmissionState.Retired, reopened.GetPackageSubmissionStatus(b, id)!.State);
        Assert.Equal(AgentInputState.Delivered, Submit(b, id, AgentInputMode.Queue).State);
        Assert.Throws<AgentSubmissionAccessException>(() => Submit(b, Guid.NewGuid(), AgentInputMode.Queue));
    }

    [Fact]
    public void SteeringIsDeliveredToTheExactRunAtABoundaryAndStopCancelsPendingInput()
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var first = store.ReserveRun(session.SessionId, "profile.test", "first");
        var run = store.TryTransitionRun(first.Key, first.Epoch, AgentRunStatus.Running, "running")!.Run;
        AgentInputReceipt Submit(AgentInputMode mode, string text) =>
            store.SubmitSessionInput(AgentLocalStore.HumanCaller, Guid.NewGuid(), session.SessionId, run.ProfileId,
                session.WorkspaceId!, mode, run.Key.RunRevision, text);
        var steer = Submit(AgentInputMode.Steer, "check the other file");
        var queue = Submit(AgentInputMode.Queue, "next");
        Assert.Null(store.GetTurn(steer.RequestId));
        using (var reopened = new AgentLocalStore(scope.Context))
        {
            Assert.Collection(reopened.GetInputStatus(session.SessionId)!.PendingMessages!,
                pending => Assert.Equal((steer.RequestId, "check the other file"), (pending.UserTurnId, pending.Text)),
                pending => Assert.Equal((queue.RequestId, "next"), (pending.UserTurnId, pending.Text)));
        }
        Assert.Equal(steer.RequestId, Assert.Single(store.DeliverSteers(run.Key, run.Epoch, completing: false)).TurnId);
        Assert.Equal(queue.RequestId, Assert.Single(store.GetInputStatus(session.SessionId)!.PendingMessages!).UserTurnId);
        Assert.Empty(store.DeliverSteers(run.Key, run.Epoch, completing: true));
        Assert.Throws<AgentUserTurnAdmissionException>(() => Submit(AgentInputMode.Steer, "too late"));
        Assert.NotNull(store.TryStopRunAndActivePermissions(run.Key, run.Epoch, "stopped"));
        Assert.Equal(AgentInputState.Cancelled, store.GetInputReceipt(AgentLocalStore.HumanCaller, queue.RequestId)!.State);
        Assert.Empty(store.GetInputStatus(session.SessionId)!.PendingMessages!);
        Assert.Null(store.AdmitNextQueuedInput());
        Assert.Equal(AgentInputState.Delivered, store.GetInputReceipt(AgentLocalStore.HumanCaller, steer.RequestId)!.State);
    }

    [Fact]
    public async Task TwoDispatchersPromoteOnlyTheOldestQueueEntryAndStaleReplaceCannotDiscardIt()
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        using var secondDispatcher = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var first = store.ReserveRun(session.SessionId, "profile.test", "first");
        var queued = Enumerable.Range(0, 2).Select(index =>
            store.SubmitSessionInput(AgentLocalStore.HumanCaller, Guid.NewGuid(), session.SessionId, first.ProfileId,
                session.WorkspaceId!, AgentInputMode.Queue, first.Key.RunRevision, $"queued {index}")).ToArray();
        AgentUserTurnAdmissionRequest NewTurn() => new(Guid.NewGuid(), session.SessionId, first.ProfileId,
            session.WorkspaceId!, "new turn", AgentRunAdmissionKind.Normal, null, new string('1', 64), []);
        Assert.Throws<AgentUserTurnAdmissionException>(() => store.AdmitUserTurn(NewTurn() with { RequireIdleSession = true }));
        var running = store.TryTransitionRun(first.Key, first.Epoch, AgentRunStatus.Running, "running")!.Run;
        Assert.NotNull(store.TryTransitionRun(first.Key, running.Epoch, AgentRunStatus.Completed, "complete"));
        Assert.Throws<AgentUserTurnAdmissionException>(() => store.AdmitUserTurn(NewTurn() with { ReplacingRevision = first.Key.RunRevision }));
        Assert.Throws<AgentUserTurnAdmissionException>(() => store.AdmitUserTurn(NewTurn() with { RequireIdleSession = true }));
        var winners = await Task.WhenAll(Task.Run(store.AdmitNextQueuedInput), Task.Run(secondDispatcher.AdmitNextQueuedInput));
        var promoted = Assert.Single(winners.OfType<AgentUserTurnAdmissionResult>()).Run;
        Assert.Equal(queued[0].RequestId, promoted.UserTurnId);
        Assert.Throws<AgentUserTurnConflictException>(() => store.AdmitUserTurn(NewTurn() with { UserTurnId = queued[1].RequestId }));
        Assert.Throws<AgentUserTurnAdmissionException>(() => store.AdmitUserTurn(NewTurn() with { ReplacingRevision = first.Key.RunRevision }));
        var replacement = store.AdmitUserTurn(NewTurn() with { ReplacingRevision = promoted.Key.RunRevision });
        Assert.Equal(promoted.Key.RunRevision + 1, replacement.Run.Key.RunRevision);
        Assert.Equal(AgentInputState.Cancelled, store.GetInputReceipt(AgentLocalStore.HumanCaller, queued[1].RequestId)!.State);
    }

    [Fact]
    public async Task ReserveRun_ConcurrentWritersAllocateUniqueRevisionsAfterLegacyCheckpoint()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        store.SaveCheckpoint(
            session.SessionId,
            7,
            AgentRunStatus.Completed,
            "Legacy checkpoint before durable runs.");

        const int writerCount = 8;
        using var startBarrier = new Barrier(writerCount + 1);
        // Every writer blocks at the barrier; dedicated threads preserve the race
        // without starving unrelated service cancellation on small thread pools.
        var reservations = Enumerable.Range(0, writerCount)
            .Select(index => Task.Factory.StartNew(() =>
            {
                startBarrier.SignalAndWait();
                return store.ReserveRun(session.SessionId, "profile.test", $"message-{index}");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();

        startBarrier.SignalAndWait();
        var runs = await Task.WhenAll(reservations);

        Assert.Equal(writerCount, runs.Select(run => run.Key.RunId).Distinct().Count());
        Assert.Equal(
            Enumerable.Range(8, writerCount).Select(value => (long)value),
            runs.Select(run => run.Key.RunRevision).Order());
        Assert.All(runs, run => Assert.Equal(AgentDurableRunStatus.Preparing, run.Status));
    }

    [Fact]
    public void SaveCheckpoint_ProjectsRunAndSessionInSameTransaction()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "project this run");

        var runningCheckpoint = store.SaveCheckpoint(
            session.SessionId,
            run.Key.RunRevision,
            AgentRunStatus.Running,
            "Running.");
        var runningRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));

        Assert.Equal(AgentDurableRunStatus.Running, runningRun.Status);
        Assert.Equal(runningCheckpoint.CreatedAtUtc, runningRun.UpdatedAtUtc);
        Assert.Null(runningRun.FinishedAtUtc);
        Assert.Equal(AgentSessionState.Active, store.GetSession(session.SessionId)?.State);

        var completedCheckpoint = store.SaveCheckpoint(
            session.SessionId,
            run.Key.RunRevision,
            AgentRunStatus.Completed,
            "Completed.");
        var completedRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));

        Assert.Equal(AgentDurableRunStatus.Completed, completedRun.Status);
        Assert.Equal(completedCheckpoint.CreatedAtUtc, completedRun.UpdatedAtUtc);
        Assert.Equal(completedCheckpoint.CreatedAtUtc, completedRun.FinishedAtUtc);
        Assert.Equal(AgentSessionState.Completed, store.GetSession(session.SessionId)?.State);
    }

    [Fact]
    public void RunBudget_PersistsAcrossSuspensionRestartAndContinuation()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "continue with one budget");
        var running = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Running."));

        var firstCharge = Assert.IsType<AgentRunBudgetState>(store.ChargeRunBudget(
            run.Key,
            running.Run.Epoch,
            new AgentRunBudgetCharge(ProviderCycles: 2, ToolCalls: 3, SubmittedContextTokens: 400)));
        Assert.Equal(new AgentRunBudgetState(2, 3, 400), firstCharge);
        var suspended = Assert.IsType<AgentRunSuspensionResult>(store.SuspendRun(
            run.Key,
            running.Run.Epoch,
            new AgentPermissionRunSuspension("request-1", "call-1", Guid.NewGuid()),
            "Waiting for permission."));

        var restarted = new AgentLocalStore(scope.Context);
        var waiting = Assert.IsType<AgentDurableRunRecord>(restarted.GetRun(run.Key.RunId));
        Assert.Equal(firstCharge, waiting.BudgetState);
        Assert.NotNull(restarted.ConsumeRunContinuation(
            run.Key,
            waiting.Epoch,
            suspended.ContinuationToken,
            AgentRunSuspensionKind.Permission,
            "Permission approved."));
        var resumed = Assert.IsType<AgentDurableRunRecord>(restarted.GetRun(run.Key.RunId));

        var cumulative = Assert.IsType<AgentRunBudgetState>(restarted.ChargeRunBudget(
            run.Key,
            resumed.Epoch,
            new AgentRunBudgetCharge(ProviderCycles: 1, ToolCalls: 2, SubmittedContextTokens: 50)));

        Assert.Equal(new AgentRunBudgetState(3, 5, 450), cumulative);
        Assert.Equal(cumulative, restarted.GetRun(run.Key.RunId)?.BudgetState);
        var saturated = Assert.IsType<AgentRunBudgetState>(restarted.ChargeRunBudget(run.Key, resumed.Epoch,
            new AgentRunBudgetCharge(long.MaxValue, long.MaxValue, long.MaxValue)));
        Assert.Equal(new AgentRunBudgetState(long.MaxValue, long.MaxValue, long.MaxValue), saturated);
        Assert.Equal(saturated, restarted.GetRun(run.Key.RunId)?.BudgetState);
    }

    [Fact]
    public void SaveCheckpoint_WhenRunProjectionFailsRollsBackCheckpointAndSessionTouch()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "fail projection");
        var sessionBefore = Assert.IsType<AgentSessionRecord>(store.GetSession(session.SessionId));

        using (var connection = OpenDatabase(store.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $$"""
                CREATE TRIGGER RejectAgentRunProjection
                BEFORE UPDATE OF Status ON AgentRuns
                WHEN OLD.RunId = '{{run.Key.RunId}}'
                BEGIN
                    SELECT RAISE(ABORT, 'projection rejected');
                END;
                """;
            command.ExecuteNonQuery();
        }

        Assert.Throws<SqliteException>(() => store.SaveCheckpoint(
            session.SessionId,
            run.Key.RunRevision,
            AgentRunStatus.Running,
            "Must roll back."));

        var persistedRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        var sessionAfter = Assert.IsType<AgentSessionRecord>(store.GetSession(session.SessionId));
        Assert.Equal(AgentDurableRunStatus.Preparing, persistedRun.Status);
        Assert.Equal(sessionBefore.State, sessionAfter.State);
        Assert.Equal(sessionBefore.UpdatedAtUtc, sessionAfter.UpdatedAtUtc);

        using var verificationConnection = OpenDatabase(store.DatabasePath);
        using var verificationCommand = verificationConnection.CreateCommand();
        verificationCommand.CommandText = """
            SELECT COUNT(*)
            FROM AgentRunCheckpoints
            WHERE SessionId = $sessionId AND RunRevision = $runRevision;
            """;
        verificationCommand.Parameters.AddWithValue("$sessionId", session.SessionId.ToString());
        verificationCommand.Parameters.AddWithValue("$runRevision", run.Key.RunRevision);
        Assert.Equal(0L, Convert.ToInt64(verificationCommand.ExecuteScalar()));
    }

    [Fact]
    public void TerminalRun_RejectsStaleEpochAndEveryNonterminalTransition()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "terminal fence");
        var running = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Running."));

        Assert.Null(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Completed,
            "Stale epoch."));
        var completed = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            running.Run.Epoch,
            AgentRunStatus.Completed,
            "Completed."));

        Assert.Null(store.TryTransitionRun(
            run.Key,
            completed.Run.Epoch,
            AgentRunStatus.Running,
            "Must not reopen."));
        Assert.Throws<InvalidOperationException>(() => store.SaveCheckpoint(
            session.SessionId,
            run.Key.RunRevision,
            AgentRunStatus.Running,
            "Legacy projection must not reopen either."));
        Assert.Equal(AgentDurableRunStatus.Completed, store.GetRun(run.Key.RunId)?.Status);
    }

    [Fact]
    public void LateTerminalCheckpointForOlderRun_DoesNotSupersedeNewerRevision()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var first = store.ReserveRun(session.SessionId, "profile.test", "first");
        var firstRunning = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            first.Key,
            first.Epoch,
            AgentRunStatus.Running,
            "First running."));
        var newer = store.ReserveRun(session.SessionId, "profile.test", "newer");
        Assert.NotNull(store.TryTransitionRun(
            newer.Key,
            newer.Epoch,
            AgentRunStatus.Running,
            "Newer running."));
        var sessionAfterNewerRun = Assert.IsType<AgentSessionRecord>(store.GetSession(session.SessionId));

        Assert.NotNull(store.TryTransitionRun(
            first.Key,
            firstRunning.Run.Epoch,
            AgentRunStatus.Interrupted,
            "First unwound late."));

        var latest = Assert.IsType<AgentRunCheckpointRecord>(store.GetLatestCheckpoint(session.SessionId));
        var sessionAfterLateCheckpoint = Assert.IsType<AgentSessionRecord>(store.GetSession(session.SessionId));
        Assert.Equal(newer.Key.RunRevision, latest.RunRevision);
        Assert.Equal(AgentRunStatus.Running, latest.Status);
        Assert.Equal(sessionAfterNewerRun.State, sessionAfterLateCheckpoint.State);
        Assert.Equal(sessionAfterNewerRun.UpdatedAtUtc, sessionAfterLateCheckpoint.UpdatedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupRecovery_InterruptsUnownedOrdinaryActiveRun(bool transitionToRunning)
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "orphaned run");
        if (transitionToRunning)
        {
            Assert.NotNull(store.TryTransitionRun(
                run.Key,
                run.Epoch,
                AgentRunStatus.Running,
                "Running."));
        }

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        Assert.Equal(AgentDurableRunStatus.Interrupted, recovered.GetRun(run.Key.RunId)?.Status);
        var checkpoint = recovered.GetLatestCheckpoint(session.SessionId);
        Assert.Equal(AgentRunStatus.Interrupted, checkpoint?.Status);
        Assert.Equal(run.Key.RunRevision, checkpoint?.RunRevision);
    }

    [Fact]
    public void StartupRecovery_CompletesStreamingAssistantTurns()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "orphaned stream");
        var running = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Running."));
        var turn = Assert.IsType<AgentTurnRecord>(store.TryAppendTextTurn(
            run.Key,
            running.Run.Epoch,
            AgentMessageRole.Assistant,
            "partial"));
        Assert.True(turn.IsStreaming);

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        var recoveredTurn = Assert.IsType<AgentTurnRecord>(recovered.GetTurn(turn.TurnId));
        Assert.False(recoveredTurn.IsStreaming);
        Assert.Equal(turn.ContentRevision + 1, recoveredTurn.ContentRevision);
    }

    [Fact]
    public void StopRun_CompletesStreamingAssistantTurns()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "stopped stream");
        var running = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Running."));
        var turn = Assert.IsType<AgentTurnRecord>(store.TryAppendTextTurn(
            run.Key,
            running.Run.Epoch,
            AgentMessageRole.Assistant,
            "partial"));

        var stopped = Assert.IsType<AgentRunStopPersistenceResult>(store.TryStopRunAndActivePermissions(
            run.Key,
            running.Run.Epoch,
            "Stopped."));

        var completed = Assert.Single(stopped.CompletedStreamingTurns);
        Assert.Equal(turn.TurnId, completed.Turn.TurnId);
        Assert.Equal("partial".Length, completed.ContentLength);
        Assert.False(Assert.IsType<AgentTurnRecord>(store.GetTurn(turn.TurnId)).IsStreaming);
    }

    [Fact]
    public void TerminalTransition_CompletesOnlyTurnsOwnedByThatRun()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var firstRun = store.ReserveRun(session.SessionId, "profile.test", "first");
        var firstRunning = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            firstRun.Key,
            firstRun.Epoch,
            AgentRunStatus.Running,
            "First running."));
        var firstTurn = Assert.IsType<AgentTurnRecord>(store.TryAppendTextTurn(
            firstRun.Key,
            firstRunning.Run.Epoch,
            AgentMessageRole.Assistant,
            "first partial"));
        var secondRun = store.ReserveRun(session.SessionId, "profile.test", "second");
        var secondRunning = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            secondRun.Key,
            secondRun.Epoch,
            AgentRunStatus.Running,
            "Second running."));
        var secondTurn = Assert.IsType<AgentTurnRecord>(store.TryAppendTextTurn(
            secondRun.Key,
            secondRunning.Run.Epoch,
            AgentMessageRole.Assistant,
            "second partial"));

        var interrupted = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            firstRun.Key,
            firstRunning.Run.Epoch,
            AgentRunStatus.Interrupted,
            "First superseded."));

        var completed = Assert.Single(interrupted.CompletedStreamingTurns);
        Assert.Equal(firstTurn.TurnId, completed.Turn.TurnId);
        Assert.False(Assert.IsType<AgentTurnRecord>(store.GetTurn(firstTurn.TurnId)).IsStreaming);
        Assert.True(Assert.IsType<AgentTurnRecord>(store.GetTurn(secondTurn.TurnId)).IsStreaming);
    }

    [Fact]
    public async Task ReentrantStopFromTurnCallbackDoesNotDeadlockOrReorderMutations()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var service = new AgentSessionService(store);
        var reserved = store.ReserveRun(session.SessionId, "profile.test", "reentrant stop");
        var lease = new AgentDurableRunLease(reserved);
        Assert.NotNull(service.TryTransitionRun(
            lease,
            AgentRunStatus.Running,
            "Running."));
        var mutationKinds = new List<AgentTurnMutationKind>();
        var stopCompletedInsideCallback = false;
        Task<AgentRunTransitionResult?>? stop = null;
        service.TurnMutated += mutation => mutationKinds.Add(mutation.Kind);
        service.TurnChanged += (_, turn) =>
        {
            if (!turn.IsStreaming || stop is not null)
            {
                return;
            }

            stop = Task.Run(() => service.TryStopRun(lease, "Stopped from callback."));
            stopCompletedInsideCallback = SpinWait.SpinUntil(
                () => stop.IsCompleted,
                TimeSpan.FromSeconds(2));
        };

        var streamingTurn = service.AppendTextTurn(
            lease,
            AgentMessageRole.Assistant,
            "partial");

        Assert.True(stopCompletedInsideCallback);
        Assert.NotNull(await stop!);
        Assert.Equal(
            [AgentTurnMutationKind.Add, AgentTurnMutationKind.Complete],
            mutationKinds);
        Assert.False(Assert.IsType<AgentTurnRecord>(store.GetTurn(streamingTurn.TurnId)).IsStreaming);
    }

    [Fact]
    public async Task RollbackRunStart_NotifiesResetBeforeReplacementTurn()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var anchor = store.AppendTextTurn(
            session.SessionId,
            AgentMessageRole.User,
            "original request");
        store.AppendTextTurn(
            session.SessionId,
            AgentMessageRole.Assistant,
            "original response");
        var service = new AgentSessionService(store);
        var lease = new AgentDurableRunLease(
            store.ReserveRun(session.SessionId, "profile.test", "replacement request"));
        var notifications = new List<string>();
        service.TranscriptReset += _ => notifications.Add("reset");
        service.TurnMutated += mutation =>
        {
            if (mutation.Kind == AgentTurnMutationKind.Add)
            {
                notifications.Add("add");
            }
        };

        var result = await service.TryStartRunAsync(
            lease,
            "replacement request",
            [],
            anchor.TurnId,
            "Running.");

        Assert.NotNull(result);
        Assert.Equal(["reset", "add"], notifications);
        Assert.Equal("replacement request", Assert.Single(result!.UserTurn.Items).TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FencedTranscriptInsert_RejectsRunCasBeforeTransaction(bool writeToolResult)
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var run = store.ReserveRun(session.SessionId, "profile.test", "fenced write");
        var running = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Running."));
        var writeAttempted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeFencedTranscriptTransaction = _ =>
        {
            writeAttempted.TrySetResult();
            releaseWrite.Task.GetAwaiter().GetResult();
        };

        var write = Task.Run(() => writeToolResult
            ? store.TryAppendToolResultTurn(
                run.Key,
                running.Run.Epoch,
                "call-1",
                "test-tool",
                "{}",
                "stale result",
                "stale result",
                structuredPayloadJson: null,
                sourcesJson: null,
                wasTruncated: false,
                isError: false,
                errorCode: null,
                backendId: null)
            : store.TryAppendTextTurn(
                run.Key,
                running.Run.Epoch,
                AgentMessageRole.Assistant,
                "stale assistant"));
        await writeAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var interrupted = store.TryTransitionRun(
            run.Key,
            running.Run.Epoch,
            AgentRunStatus.Interrupted,
            "Superseded before transcript transaction.");
        releaseWrite.TrySetResult();

        Assert.NotNull(interrupted);
        Assert.Null(await write.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(store.ListTurns(session.SessionId));
    }

    [Fact]
    public async Task FencedRunStart_NewerReservationPreservesTranscriptAndPreparingState()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var session = CreateSession(store);
        var anchor = store.AppendTextTurn(
            session.SessionId,
            AgentMessageRole.User,
            "original user turn");
        var response = store.AppendTextTurn(
            session.SessionId,
            AgentMessageRole.Assistant,
            "original response");
        var staleRun = store.ReserveRun(
            session.SessionId,
            "profile.test",
            "replacement user turn");
        var transactionAttempted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTransaction = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeFencedTranscriptTransaction = kind =>
        {
            if (kind != AgentTranscriptMutationKind.UserRunStart)
            {
                return;
            }

            transactionAttempted.TrySetResult();
            releaseTransaction.Task.GetAwaiter().GetResult();
        };

        var start = Task.Run(() => store.TryStartRun(
            staleRun.Key,
            staleRun.Epoch,
            "replacement user turn",
            [],
            anchor.TurnId,
            "Running."));
        await transactionAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var newerRun = store.ReserveRun(
            session.SessionId,
            "profile.test",
            "newer user turn");
        releaseTransaction.TrySetResult();

        Assert.Null(await start.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(
            [anchor.TurnId, response.TurnId],
            store.ListTurns(session.SessionId).Select(turn => turn.TurnId));
        Assert.Equal(AgentDurableRunStatus.Preparing, store.GetRun(staleRun.Key.RunId)?.Status);
        Assert.Equal(AgentDurableRunStatus.Preparing, store.GetRun(newerRun.Key.RunId)?.Status);
        Assert.Null(store.GetLatestCheckpoint(session.SessionId));
    }

    private static AgentSessionRecord CreateSession(AgentLocalStore store)
    {
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Durable run tests");
        return store.CreateSession("Session", workspaceId: workspace.WorkspaceId);
    }
}

internal sealed class DurableRunTestScope : IDisposable
{
    internal static SqliteConnection OpenDatabase(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private DurableRunTestScope(string rootPath)
    {
        RootPath = rootPath;
        Context = new DurableRunTestPackageContext(rootPath);
    }

    public string RootPath { get; }

    public IPackageContext Context { get; }

    public static DurableRunTestScope Create()
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-agent-durable-run-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        return new DurableRunTestScope(rootPath);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(RootPath, recursive: true);
        }
        catch
        {
            // Cleanup must not hide an assertion failure.
        }
    }
}

internal sealed class DurableRunTestPackageContext(string rootPath) : IPackageContext
{
    public string PackageId => "test.package.agent.durable-runs";

    public string Version { get; } = "1.0.0";

    public string ContentRootPath => AppContext.BaseDirectory;

    public IPackageStorageContext Storage { get; } = new DurableRunTestStorageContext(rootPath);

    public IPackageSettings Settings { get; } = new DurableRunTestSettings();

    public IPackageSecrets Secrets { get; } = new DurableRunTestSecrets();


    public Sunder.Sdk.Logging.IPackageLogging Logging { get; } =
        Sunder.Sdk.Logging.NullPackageLogging.Instance;
}

internal sealed class DurableRunTestStorageContext : IPackageStorageContext
{
    public DurableRunTestStorageContext(string rootPath)
    {
        Directory.CreateDirectory(rootPath);
        Files = new DurableRunTestFileStore(Path.Combine(rootPath, "files"));
        RoleLocalWorkspace = new TestPackageRoleLocalWorkspace(rootPath);
    }

    public IPackageFileStore Files { get; }

    public IPackageKeyValueStore State { get; } = new DurableRunTestKeyValueStore();

    public IPackageRoleLocalWorkspace RoleLocalWorkspace { get; }
}

internal sealed class DurableRunTestFileStore(string rootPath) : TestPackageFileStoreBase(rootPath);

internal sealed class DurableRunTestKeyValueStore : IPackageKeyValueStore
{
    private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

    public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TestPackageStorageGuards.Key(key);
        return Task.FromResult(_values.GetValueOrDefault(key));
    }

    public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TestPackageStorageGuards.Key(key);
        TestPackageStorageGuards.Value(value);
        _values[key] = value;
        return Task.CompletedTask;
    }

    public Task<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TestPackageStorageGuards.Key(key);
        return Task.FromResult(_values.ContainsKey(key));
    }

    public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TestPackageStorageGuards.Key(key);
        _values.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListKeysAsync(
        string? prefix = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TestPackageStorageGuards.Prefix(prefix);
        return Task.FromResult<IReadOnlyList<string>>(
            _values.Keys
                .Where(key => prefix is null || key.StartsWith(prefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray());
    }
}

internal sealed class DurableRunTestSettings : EmptyPackageSettings;

internal sealed class DurableRunTestSecrets : InMemoryPackageSecrets;
