extern alias AgentCore;

using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using AgentCore::Sunder.Package.Agent.PackageViews;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Xunit;
using CorePresentation = AgentCore::Sunder.Package.Agent.Shared.PackageViews;
using AppModels = AgentCore::Sunder.Package.Agent.Contracts.Models;
using AgentToolPresentationService = AgentCore::Sunder.Package.Agent.Services.AgentToolPresentationService;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentToolExecutionLedgerTests
{
    [Theory]
    [InlineData("answer")]
    [InlineData("stop")]
    [InlineData("replace")]
    public async Task DurableQuestion_SurvivesRestartAndAcceptsOnlyItsExactAnswer(string decision)
    {
        using var scope = DurableRunTestScope.Create();
        using var first = new AgentLocalStore(scope.Context);
        var workspace = new AgentWorkspaceService(first).CreateWorkspace("Design");
        var root = first.CreateSession("Parent", workspaceId: workspace.WorkspaceId);
        var child = first.CreateSession("Child", parentSessionId: root.SessionId, workspaceId: workspace.WorkspaceId);
        var request = new AgentUserTurnAdmissionRequest(Guid.NewGuid(), child.SessionId, "profile", workspace.WorkspaceId,
            "Choose a colour.", AgentRunAdmissionKind.Normal, null, new string('a', 64), []);
        var admitted = first.AdmitUserTurn(request).Run;
        var key = admitted.Key;
        var running = first.TryBeginAdmittedRunExecution(key, admitted.Epoch, "Started.")!.Run;
        var question = Assert.Single(first.TryPrepareToolExecutions(key, running.Epoch, [
            Prepare("ask-colour", "question", """{"question":"Which colour?","options":["Teal","Amber"]}""",
                true, "younics.ai.agent")])!).Execution;
        Assert.NotNull(first.WaitForQuestion(key, running.Epoch, question.ExecutionId));
        Assert.Null(first.WaitForQuestion(key, running.Epoch, question.ExecutionId));
        first.Dispose();

        using var reopened = new AgentLocalStore(scope.Context);
        reopened.RecoverRuntimeState();
        var pending = Assert.IsType<AgentPendingQuestion>(reopened.GetPendingQuestion(root.SessionId));
        Assert.Equal((child.SessionId, key.RunId, key.RunRevision, question.ExecutionId),
            (pending.SessionId, pending.RunId, pending.RunRevision, pending.QuestionId));
        Assert.Equal("Which colour?", pending.Prompt);
        Assert.Equal(["Teal", "Amber"], pending.Options);
        Assert.Empty(reopened.ListPreparingAdmissions(10));
        var snapshot = await reopened.ReadChatSnapshotAsync(1,
            new AgentChatSnapshotRequest(5, PreferredWorkspaceId: workspace.WorkspaceId, PreferredSessionId: root.SessionId));
        Assert.Equal(pending.QuestionId, snapshot.SelectedSession?.PendingQuestion?.QuestionId);
        var other = new AgentWorkspaceService(reopened).CreateWorkspace("Separate");
        var unrelated = reopened.CreateSession("Unrelated", workspaceId: other.WorkspaceId);
        reopened.UpdateSession(child with { RootSessionId = unrelated.SessionId });
        Assert.Null(reopened.GetPendingQuestion(unrelated.SessionId));
        Assert.Equal(pending.QuestionId, reopened.GetPendingQuestion(root.SessionId)?.QuestionId);
        reopened.UpdateSession(child);
        Assert.Throws<AgentOwnerOperationException>(() => reopened.AnswerQuestion(root.SessionId, key.RunRevision, pending.QuestionId, "Teal"));
        Assert.Throws<AgentOwnerOperationException>(() => reopened.AnswerQuestion(child.SessionId, key.RunRevision + 1, pending.QuestionId, "Teal"));
        var waiting = reopened.GetRun(key.RunId)!;
        if (decision == "answer")
        {
            const string answer = "  Teal, with an amber border.\n";
            Assert.NotNull(reopened.AnswerQuestion(child.SessionId, key.RunRevision, pending.QuestionId, answer).NewResult);
            Assert.Null(reopened.AnswerQuestion(child.SessionId, key.RunRevision, pending.QuestionId, answer).NewResult);
            Assert.Throws<AgentOwnerOperationException>(() => reopened.AnswerQuestion(child.SessionId, key.RunRevision, pending.QuestionId, answer.Trim()));
            using var afterAnswer = new AgentLocalStore(scope.Context);
            afterAnswer.RecoverRuntimeState();
            var ready = Assert.Single(afterAnswer.ListPreparingAdmissions(10));
            Assert.Equal(key, ready.Key);
            var resumed = afterAnswer.TryBeginAdmittedRunExecution(key, ready.Epoch, "Continuing.")!.Run;
            Assert.Equal(running.ExecutionStartedAtUtc, resumed.ExecutionStartedAtUtc);
            Assert.Null(afterAnswer.TryBeginAdmittedRunExecution(key, ready.Epoch, "Duplicate claim."));
            Assert.Equal(answer, afterAnswer.GetToolExecutionResult(pending.QuestionId)?.Content);
            Assert.Single(afterAnswer.ListLifecycleOutboxEvents(), item => item.Kind == AgentLifecycleEventKind.UserTurnAdded);
        }
        else
        {
            if (decision == "stop")
                Assert.NotNull(reopened.TryStopRunAndActivePermissions(key, waiting.Epoch, "Stopped."));
            else
                reopened.AdmitUserTurn(request with { UserTurnId = Guid.NewGuid(), ReplacingRevision = key.RunRevision });
            Assert.Throws<AgentOwnerOperationException>(() => reopened.AnswerQuestion(child.SessionId, key.RunRevision, pending.QuestionId, "Teal"));
            Assert.Equal(AgentToolExecutionStatus.Failed, reopened.GetToolExecution(pending.QuestionId)?.Status);
        }
        Assert.Null(reopened.GetPendingQuestion(root.SessionId));
        Assert.Empty(reopened.ListSessionPermissionApprovals(child.SessionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedPackageSubmissionReportsAndCancelsADurableQuestion(bool answerAccepted)
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var session = Assert.Single(store.ListSessions());
        const string caller = "example.automation";
        var requestId = Guid.NewGuid();
        store.SetSubmissionGrant(session.SessionId, session.WorkspaceId!, session.ProfileId!, caller, false);
        store.SubmitSessionInput(caller, requestId, session.SessionId, session.ProfileId!, session.WorkspaceId!,
            AgentInputMode.Queue, 0, "Choose a colour.");
        var admitted = store.AdmitNextQueuedInput()!.Run;
        var key = admitted.Key;
        var running = store.TryBeginAdmittedRunExecution(key, admitted.Epoch, "Started.")!.Run;
        var question = Assert.Single(store.TryPrepareToolExecutions(key, running.Epoch, [
            Prepare("ask-colour", "question", """{"question":"Which colour?"}""", true, "younics.ai.agent")])!).Execution;
        Assert.NotNull(store.WaitForQuestion(key, running.Epoch, question.ExecutionId));

        var waiting = store.GetPackageSubmissionStatus(caller, requestId)!;
        Assert.Equal(AgentSubmissionState.WaitingForApproval, waiting.State);
        Assert.Equal(key.RunId, waiting.RunId);
        Assert.Equal(key.RunRevision, waiting.RunRevision);
        Assert.Null(waiting.ResponsePreview);
        if (answerAccepted)
        {
            Assert.NotNull(store.AnswerQuestion(session.SessionId, key.RunRevision, question.ExecutionId, "Teal").NewResult);
            Assert.Equal(waiting with { State = AgentSubmissionState.Preparing }, store.GetPackageSubmissionStatus(caller, requestId));
        }

        var stop = new AgentRunStopCoordinator(new AgentSessionService(store), null!, null!, new AgentActiveRunRegistry(), null!);
        var cancelled = await stop.CancelPackageSubmissionAsync(caller, requestId, default);
        Assert.Equal(waiting with { State = AgentSubmissionState.Cancelled }, cancelled);
        Assert.Null(store.GetPendingQuestion(session.SessionId));
    }

    [Fact]
    public void PrepareBatch_PersistsEveryCallAndTranscriptItemAtomically()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var preparations = new[]
        {
            Prepare("call-1", "read_file", "{\"path\":\"one\"}", isReadOnly: true),
            Prepare("call-2", "write_file", "{\"path\":\"two\"}", isReadOnly: false),
        };

        var persisted = Assert.IsAssignableFrom<IReadOnlyList<AgentToolExecutionPreparationResult>>(
            store.TryPrepareToolExecutions(run.Key, running.Run.Epoch, preparations));

        Assert.Equal(2, persisted.Count);
        Assert.All(store.ListToolExecutions(session.SessionId), execution =>
            Assert.Equal(AgentToolExecutionStatus.Prepared, execution.Status));
        var callItems = store.ListTurns(session.SessionId)
            .SelectMany(turn => turn.Items)
            .Where(item => item.Kind == AgentTurnItemKind.ToolCall)
            .ToArray();
        Assert.Equal(2, callItems.Length);
        Assert.All(callItems, item =>
        {
            Assert.NotNull(item.ToolExecutionId);
            Assert.Equal(AgentToolExecutionStatus.Prepared, item.ToolExecutionStatus);
        });

        Assert.Throws<InvalidOperationException>(() => store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "read_file", "{\"path\":\"changed\"}", isReadOnly: true)]));
        Assert.Equal(2, store.ListToolExecutions(session.SessionId).Count);
        Assert.Equal(2, store.ListTurns(session.SessionId).Count);
    }

    [Fact]
    public void ExecutionProvenance_SurvivesRestartAndProjectsFromTheAuthoritativeLedger()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare(
                "call-1",
                "read",
                "{\"path\":\"src/Owned.cs\"}",
                isReadOnly: true,
                ownerPackageId: "younics.ai.agent.tools.files",
                toolSchemaId: "files.read",
                toolSchemaVersion: "1",
                executionTargetOwnerPackageId: "younics.ai.agent.execution.local")])!);

        var restarted = new AgentLocalStore(scope.Context);
        var execution = Assert.IsType<AgentToolExecutionRecord>(
            restarted.GetToolExecution(prepared.Execution.ExecutionId));
        Assert.Equal("younics.ai.agent.tools.files", execution.OwnerPackageId);
        Assert.Equal("files.read", execution.ToolSchemaId);
        Assert.Equal("1", execution.ToolSchemaVersion);
        Assert.Equal("younics.ai.agent.execution.local", execution.ExecutionTargetOwnerPackageId);
        var item = Assert.Single(restarted.ListTurns(session.SessionId)).Items[0];
        Assert.Equal(execution.ExecutionId, item.ToolExecutionId);
        Assert.Equal(execution.OwnerPackageId, item.ToolOwnerPackageId);
        Assert.Equal(execution.ToolSchemaId, item.ToolSchemaId);
        Assert.Equal(execution.ToolSchemaVersion, item.ToolSchemaVersion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommandObservationRequiresItsOriginalReceiptAndSurvivingTranscript(bool deleteSession)
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Site");
        var session = store.CreateSession("Preview", workspaceId: workspace.WorkspaceId);
        var run = store.ReserveRun(session.SessionId, "profile", "Serve");
        var started = store.TryStartRun(run.Key, run.Epoch, "Serve", [], null, "Running")!;
        var epoch = started.Transition.Run.Epoch;
        const string owner = "younics.ai.agent.tools.shell";
        const string target = "younics.ai.agent.execution.local";
        var preparation = Prepare("call", "shell", """{"command":"echo hello"}""", false, owner, executionTargetOwnerPackageId: target);
        var execution = Assert.Single(store.TryPrepareToolExecutions(run.Key, epoch, [preparation])!).Execution;
        Assert.NotNull(store.TryStartToolExecution(run.Key, epoch, execution.ExecutionId, execution.InvocationFingerprint));
        var notice = new AgentToolNotice(Guid.NewGuid(), run.Key, execution.CallId, "shell", owner, target);
        var finished = new ShellObservation("Completed", "Exited with code 0", "hello", false, null);
        Assert.True(store.ObserveCommand(notice, finished).Pending);
        Assert.Null(store.GetTurn(notice.Id));

        var result = store.TryCompleteToolExecution(run.Key, epoch, execution.ExecutionId, AgentToolExecutionStatus.Completed,
            new("shell", "Queued", Content: "Queued receipt", StructuredPayloadJson: JsonSerializer.Serialize(new { commandId = notice.Id, state = "queued" })), "completed")!;
        Assert.NotNull(store.TryTransitionRun(run.Key, epoch, AgentRunStatus.Completed, "Done"));
        Assert.Null(store.ObserveCommand(notice with { Id = Guid.NewGuid() }, finished).Turn);
        Assert.Null(store.ObserveCommand(notice with { OwnerPackageId = "other" }, finished).Turn);
        Assert.Null(store.ObserveCommand(notice with { ExecutionTargetOwnerPackageId = "other" }, finished).Turn);
        Assert.Null(store.ObserveCommand(notice with { Run = run.Key with { RunRevision = 42 } }, finished).Turn);
        var id = result.ToolResultTurn.TurnId;
        Assert.Contains("Queued · echo hello", Assert.Single(store.GetTranscriptHeader(id)!.Items).ToolHeaderHint);
        Assert.Equal(AgentToolExecutionStatus.Started, store.GetTranscriptToolDetail(new(session.SessionId, execution.ExecutionId))!.Status);
        var running = new ShellObservation("Running", "Running", "hel", false, null);
        var first = store.ObserveCommand(notice, running).Turn!;
        Assert.Equal(id, first.TurnId);
        Assert.Null(store.ObserveCommand(notice, running).Turn);
        var turn = Assert.IsType<AgentTurnRecord>(store.ObserveCommand(notice, finished).Turn);
        Assert.Equal(result.ToolResultTurn.TurnSequence, turn.TurnSequence);
        Assert.True(turn.ContentRevision > first.ContentRevision);
        Assert.Null(store.ObserveCommand(notice, finished).Turn);
        Assert.Null(store.ObserveCommand(notice, running).Turn);
        var detail = store.GetTranscriptToolDetail(new(session.SessionId, execution.ExecutionId))!;
        Assert.Equal("hello", detail.OutputText);
        Assert.Equal(Assert.Single(turn.Items).ToolDetailRevision, detail.Revision);
        Assert.Equal("Queued receipt", store.GetToolExecutionResult(execution.ExecutionId)!.Content);
        Assert.Null(store.GetToolExecutionResult(execution.ExecutionId)!.PresentationPayloadJson);
        Assert.Null(Assert.Single(store.GetTurn(id)!.Items).PresentationPayloadJson);
        Assert.DoesNotContain(store.ListTurns(session.SessionId), AgentToolNotice.IsNotice);

        if (deleteSession) store.DeleteSessionTree(session.SessionId);
        else store.RollbackTranscript(session.SessionId, started.UserTurn.TurnId);
        var late = store.ObserveCommand(notice, finished);
        Assert.False(late.Pending);
        Assert.Null(late.Turn);
        Assert.Null(store.GetTurn(notice.Id));
    }

    [Fact]
    public void DispatchAndCompletion_UseCasAndPersistExactlyOneLinkedResult()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "read_file", "{}", isReadOnly: true)])!);

        var started = Assert.IsType<AgentToolExecutionStartResult>(store.TryStartToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));
        Assert.Equal(AgentToolExecutionStatus.Started, started.Execution.Status);
        Assert.Null(store.TryStartToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));

        var completed = Assert.IsType<AgentToolExecutionCompletionResult>(store.TryCompleteToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            AgentToolExecutionStatus.Completed,
            new AgentToolResult("read_file", new string('s', 3000), Content: "result"),
            new string('c', 200)));

        Assert.Equal(AgentToolExecutionStatus.Completed, completed.Execution.Status);
        Assert.Equal(AgentLocalStore.MaxToolExecutionOutcomeCodeLength, completed.Execution.OutcomeCode?.Length);
        Assert.Equal(AgentLocalStore.MaxToolExecutionOutcomeSummaryLength, completed.Execution.OutcomeSummary?.Length);
        var resultItems = store.ListTurns(session.SessionId)
            .SelectMany(turn => turn.Items)
            .Where(item => item.Kind == AgentTurnItemKind.ToolResult)
            .ToArray();
        var resultItem = Assert.Single(resultItems);
        Assert.Equal(prepared.Execution.ExecutionId, resultItem.ToolExecutionId);
        Assert.Equal(AgentToolExecutionStatus.Completed, resultItem.ToolExecutionStatus);
        Assert.Null(store.TryCompleteToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            AgentToolExecutionStatus.Completed,
            new AgentToolResult("read_file", "duplicate"),
            "duplicate"));
        Assert.Single(
            store.ListTurns(session.SessionId)
                .SelectMany(turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult);
        var recorded = Assert.IsType<AgentToolResult>(
            store.GetToolExecutionResult(prepared.Execution.ExecutionId));
        Assert.Equal("read_file", recorded.ToolId);
        Assert.Equal("result", recorded.Content);
        Assert.False(recorded.IsError);
        Assert.False(recorded.RequiresPromptContextRefresh);
    }

    [Fact]
    public void StartedExecution_CanCompleteAsAmbiguousDuringLiveRun()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-ambiguous", "mutate_remote", "{}", isReadOnly: false)])!);
        _ = Assert.IsType<AgentToolExecutionStartResult>(store.TryStartToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));

        var completion = Assert.IsType<AgentToolExecutionCompletionResult>(store.TryCompleteToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            AgentToolExecutionStatus.Ambiguous,
            new AgentToolResult(
                "mutate_remote",
                "Outcome uncertain.",
                Content: "Effects may have occurred.",
                IsError: true,
                ErrorCode: AgentToolResultErrorCodes.ToolOutcomeAmbiguous),
            AgentToolResultErrorCodes.ToolOutcomeAmbiguous));

        Assert.Equal(AgentToolExecutionStatus.Ambiguous, completion.Execution.Status);
        var result = Assert.Single(
            store.ListTurns(session.SessionId).SelectMany(turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult);
        Assert.Equal(AgentToolExecutionStatus.Ambiguous, result.ToolExecutionStatus);
        Assert.Equal(AgentToolResultErrorCodes.ToolOutcomeAmbiguous, result.ErrorCode);
    }

    [Fact]
    public async Task StartedExecution_LiveHeaderMatchesAuthoritativeDetailAndExpands()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("live-call", "read_file", "{\"path\":\"live.txt\"}", isReadOnly: true)])!);

        var started = Assert.IsType<AgentToolExecutionStartResult>(store.TryStartToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));
        var projectedTurn = CorePresentation.TranscriptTurnTransportProjection.ProjectToolHeaders(
            AgentRoleBoundary.As<AppModels.AgentTurnRecord>(started.ToolCallTurn));
        var projectedItem = Assert.Single(projectedTurn.Items);
        var detail = Assert.IsType<AgentTranscriptToolDetailRecord>(store.GetTranscriptToolDetail(new(
            session.SessionId,
            projectedItem.ToolExecutionId,
            projectedItem.CallId,
            projectedItem.ItemId,
            projectedTurn.RunId,
            projectedTurn.RunRevision)));

        Assert.Equal(prepared.ToolCallTurn.UpdatedAtUtc, started.ToolCallTurn.UpdatedAtUtc);
        Assert.Equal(Assert.Single(prepared.ToolCallTurn.Items).ToolDetailRevision + 1, detail.Revision);
        Assert.Equal(AppModels.AgentToolExecutionStatus.Started, projectedItem.ToolExecutionStatus);
        Assert.Equal(detail.Revision, projectedItem.ToolDetailRevision);
        Assert.True(projectedItem.ToolHasDetails);

        var projection = CorePresentation.TranscriptRowProjector<AgentTranscriptRowViewModel>
            .DescribeTool(projectedTurn, projectedItem);
        using var state = new CorePresentation.TranscriptToolDetailState(
            projection,
            (request, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(AgentRoleBoundary.As<AppModels.AgentTranscriptToolDetailRecord?>(
                    store.GetTranscriptToolDetail(AgentRoleBoundary.As<AgentTranscriptToolDetailRequest>(request))!));
            },
            new AgentToolPresentationService().ResolveAsync);
        var request = Assert.IsType<CorePresentation.TranscriptToolExpansionRequest>(state.BeginExpansion());
        var loaded = await state.LoadAsync(request, CancellationToken.None);

        Assert.True(state.TryMaterialize(request, loaded, out var materialized));
        Assert.NotNull(materialized);
        Assert.True(state.CommitExpanded(request));
        Assert.Equal(CorePresentation.TranscriptToolExpansionState.Expanded, state.State);
        Assert.Equal("{\"path\":\"live.txt\"}", loaded?.Detail.ArgumentsJson);
        Assert.Equal(AppModels.AgentToolExecutionStatus.Started, loaded?.Detail.Status);
    }

    [Theory]
    [InlineData(false, AgentToolExecutionStatus.Completed)]
    [InlineData(true, AgentToolExecutionStatus.Failed)]
    public void ReplacingChildSuspensionResult_AtomicallyRefreshesLedgerAndReloadedDetailStatus(
        bool isError,
        AgentToolExecutionStatus expectedStatus)
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("child-call", "delegate_tasks", "{\"task\":\"review\"}", isReadOnly: false)])!);
        Assert.NotNull(store.TryStartToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));
        var childSessionId = Guid.NewGuid();
        var suspension = Assert.IsType<AgentToolExecutionSuspensionResult>(
            store.SuspendRunAndCompleteToolExecution(
                run.Key,
                running.Run.Epoch,
                new AgentChildJoinRunSuspension(
                    Guid.NewGuid(),
                    "delegate_tasks",
                    "{\"task\":\"review\"}",
                    [new AgentChildJoinTask(childSessionId, "child-call", "Reviewer")],
                    []),
                "Waiting for child.",
                prepared.Execution.ExecutionId,
                new AgentToolResult("delegate_tasks", "Subagent work is continuing."),
                "child-suspension-durable"));
        var waitingRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        var finalSummary = isError
            ? "One or more subagent tasks ended without completing."
            : "Subagent tasks completed.";
        var finalResult = new AgentToolResult(
            "delegate_tasks",
            finalSummary,
            Content: isError ? "Reviewer failed." : "Reviewer completed.",
            IsError: isError,
            ErrorCode: isError ? AgentToolResultErrorCodes.SubagentRunFailed : null);
        var transcriptEpoch = store.GetTranscriptEpoch(session.SessionId);
        var activityBefore = store.ReadActivityGroupForTurn(session.SessionId, prepared.ToolCallTurn.TurnId)!;

        var replaced = store.TryReplaceChildSuspensionToolResult(
            run.Key,
            waitingRun.Epoch,
            "child-call",
            finalResult);

        Assert.NotNull(replaced);
        Assert.Equal(transcriptEpoch + 1, store.GetTranscriptEpoch(session.SessionId));
        var activityAfter = store.ReadActivityGroupForTurn(session.SessionId, prepared.ToolCallTurn.TurnId)!;
        Assert.Equal(activityBefore.TranscriptEpoch, activityAfter.TranscriptEpoch);
        Assert.True(activityAfter.Revision > activityBefore.Revision);
        Assert.Null(store.GetLatestSessionContextCheckpoint(session.SessionId));
        var restarted = new AgentLocalStore(scope.Context);
        var execution = Assert.IsType<AgentToolExecutionRecord>(
            restarted.GetToolExecution(prepared.Execution.ExecutionId));
        Assert.Equal(expectedStatus, execution.Status);
        Assert.Equal(finalSummary, execution.OutcomeSummary);
        Assert.True(execution.UpdatedAtUtc > suspension.Completion.Execution.UpdatedAtUtc);
        var headerTurn = Assert.Single(
            restarted.ListRecentTranscriptHeaders(session.SessionId, 10),
            turn => turn.TurnId == prepared.ToolCallTurn.TurnId);
        var header = Assert.Single(headerTurn.Items);
        Assert.Equal(expectedStatus, header.ToolExecutionStatus);
        Assert.Equal(isError ? finalSummary : null, header.ToolErrorSummary);
        Assert.Equal(isError ? null : finalSummary, header.ToolHeaderHint);
        var detail = Assert.IsType<AgentTranscriptToolDetailRecord>(
            restarted.GetTranscriptToolDetail(new(
                session.SessionId,
                prepared.Execution.ExecutionId)));
        Assert.Equal(expectedStatus, detail.Status);
        Assert.Equal(isError, detail.IsError);
        Assert.Equal(finalSummary, detail.ResultSummary);
        Assert.Equal(Assert.Single(suspension.Completion.ToolResultTurn.Items).ToolDetailRevision + 1, detail.Revision);
        Assert.Equal(header.ToolDetailRevision, detail.Revision);
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("commit")]
    [InlineData("changed-link")]
    public void ChildAdmissions_ActivateOnlyWithExactCommittedJoinAndRecoverWithoutReplay(string outcome)
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(run.Key, running.Run.Epoch,
            [Prepare("delegate", "delegate_tasks", """{"tasks":[{},{}]}""", true, "younics.ai.agent.subagents")])!);
        var execution = prepared.Execution;
        Assert.NotNull(store.TryStartToolExecution(run.Key, running.Run.Epoch, execution.ExecutionId, execution.InvocationFingerprint));
        var now = DateTimeOffset.UtcNow;
        var profile = new AgentProfileRecord("child", "Engineer", null, null, null, null, null, null, now, now);
        var request = new AgentChildRunRequest(session.SessionId, run.Key.RunId, run.Key.RunRevision, "delegate",
            session.WorkspaceId!, null, profile, "inspect the existing work", "Engineer");
        var first = store.StageChildAdmission(request, 0);
        Assert.Null(store.ReadChildAdmissionReceipts(run.Key, "delegate"));
        var repeat = store.StageChildAdmission(request, 0);
        Assert.True(repeat.Admission.IsExisting);
        Assert.Equal(first.Admission.Run.Key, repeat.Admission.Run.Key);
        Assert.Throws<AgentUserTurnConflictException>(() => store.StageChildAdmission(request with { UserMessage = "different" }, 0));
        Assert.Throws<AgentUserTurnAdmissionException>(() => store.StageChildAdmission(request with { ParentRunRevision = 99 }, 0));
        var second = store.StageChildAdmission(request, 1);
        var recoveredReceipt = store.ReadChildAdmissionReceipts(run.Key, "delegate");
        Assert.Equal(AgentToolResultErrorCodes.ChildAdmitted, recoveredReceipt!.ErrorCode);
        Assert.Contains(second.Session.SessionId.ToString(), recoveredReceipt.StructuredPayloadJson);
        Assert.NotEqual(first.Session.SessionId, second.Session.SessionId);
        Assert.Empty(store.ListPreparingAdmissions(64));
        var join = new AgentChildJoinRunSuspension(Guid.NewGuid(), "delegate_tasks", "{}",
            [new(first.Session.SessionId, "delegate", "Engineer", 0), new(second.Session.SessionId, "delegate", "Reviewer", 1)], []);
        var receipt = new AgentToolResult("delegate_tasks", "Waiting for children.", ErrorCode: AgentToolResultErrorCodes.ChildAdmitted);
        Assert.Throws<InvalidOperationException>(() => store.SuspendRunAndCompleteToolExecution(run.Key, running.Run.Epoch,
            join with { OutstandingTasks = [join.OutstandingTasks[0], join.OutstandingTasks[1] with { AdmissionSlot = 0 }] },
            receipt.Summary, execution.ExecutionId, receipt, "child-suspension-durable"));
        Assert.Empty(store.ListPreparingAdmissions(64));
        if (outcome == "commit")
        {
            Assert.NotNull(store.SuspendRunAndCompleteToolExecution(run.Key, running.Run.Epoch, join,
                receipt.Summary, execution.ExecutionId, receipt, "child-suspension-durable"));
        }
        else if (outcome == "changed-link")
        {
            store.UpdateSession(second.Session with { ParentToolCallId = "another-call" });
            Assert.Null(store.ReadChildAdmissionReceipts(run.Key, "delegate"));
            Assert.Throws<AgentUserTurnConflictException>(() => store.StageChildAdmission(request, 1));
            Assert.NotNull(store.TryCompleteToolExecution(run.Key, running.Run.Epoch, execution.ExecutionId,
                AgentToolExecutionStatus.Failed, new("delegate_tasks", "Rejected.", IsError: true), "failed"));
            Assert.Equal(AgentDurableRunStatus.Interrupted, store.GetRun(first.Admission.Run.Key.RunId)!.Status);
            Assert.Equal(AgentDurableRunStatus.AwaitingParent, store.GetRun(second.Admission.Run.Key.RunId)!.Status);
        }
        var restarted = new AgentLocalStore(scope.Context);
        restarted.RecoverInterruptedWork();
        if (outcome != "commit")
        {
            Assert.Empty(restarted.ListPreparingAdmissions(64));
            Assert.Equal(AgentDurableRunStatus.Interrupted, restarted.GetRun(first.Admission.Run.Key.RunId)!.Status);
            Assert.Equal(AgentDurableRunStatus.Interrupted, restarted.GetRun(second.Admission.Run.Key.RunId)!.Status);
        }
        else
        {
            VerifyCommittedJoin(restarted, run, first.Admission, second.Admission);
        }
    }

    [Theory]
    [InlineData(true, "original")]
    [InlineData(false, "original")]
    [InlineData(true, "other-workspace")]
    [InlineData(false, "other-parent")]
    [InlineData(false, "invalid-turn")]
    [InlineData(false, "reused")]
    public void BackgroundScoutReturnsOneResultAtABoundaryOrAfterParentCompletesAndRestarts(bool parentStillRunning, string link)
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Scout workspace");
        var session = store.CreateSession("Director", profileId: "director", workspaceId: workspace.WorkspaceId);
        var parentAdmission = store.AdmitUserTurn(new(Guid.NewGuid(), session.SessionId, "director", workspace.WorkspaceId,
            "Ask Scout", AgentRunAdmissionKind.Normal, null, new string('a', 64), []));
        var parent = store.TryBeginAdmittedRunExecution(parentAdmission.Run.Key, parentAdmission.Run.Epoch, "Working")!.Run;
        var call = Prepare("scout-call", "delegate_tasks", """{"background":true,"tasks":[{"subagent_type":"scout","prompt":"Read"}]}""",
            true, AgentDelegationProtocol.SubagentsPackage);
        var execution = Assert.Single(store.TryPrepareToolExecutions(parent.Key, parent.Epoch, [call])!).Execution;
        Assert.NotNull(store.TryStartToolExecution(parent.Key, parent.Epoch, execution.ExecutionId, execution.InvocationFingerprint));
        var now = DateTimeOffset.UtcNow;
        var profile = new AgentProfileRecord("scout", "Scout", null, null, null, null, null, null, now, now);
        var request = new AgentChildRunRequest(session.SessionId, parent.Key.RunId, parent.Key.RunRevision,
            execution.CallId, workspace.WorkspaceId, "map", profile, "Read", "Scout");
        Assert.Throws<AgentUserTurnAdmissionException>(() => store.StageChildAdmission(request, 0));
        var child = store.StageChildAdmission(request, 0, background: true);
        Assert.True(store.StageChildAdmission(request, 0, background: true).Admission.IsExisting);
        Assert.Empty(store.ListPreparingAdmissions(64));

        var receipt = store.ReadChildAdmissionReceipts(parent.Key, execution.CallId)!;
        Assert.Equal(AgentToolResultErrorCodes.BackgroundChildAdmitted, receipt.ErrorCode);
        Assert.NotNull(store.TryCompleteToolExecution(parent.Key, parent.Epoch, execution.ExecutionId,
            AgentToolExecutionStatus.Completed, receipt, receipt.ErrorCode!));
        Assert.Equal(AgentDurableRunStatus.Running, store.GetRun(parent.Key.RunId)!.Status);
        Assert.Empty(store.DeliverSteers(parent.Key, parent.Epoch, completing: false));
        if (!parentStillRunning)
            Assert.NotNull(store.TryTransitionRun(parent.Key, parent.Epoch, AgentRunStatus.Completed, "Director finished"));

        using var reopened = new AgentLocalStore(scope.Context);
        if (!parentStillRunning) reopened.RecoverInterruptedWork();
        Assert.Null(reopened.AdmitNextQueuedInput());
        var preparing = Assert.Single(reopened.ListPreparingAdmissions(64));
        Assert.Equal(child.Admission.Run.Key, preparing.Key);
        var scout = reopened.TryBeginAdmittedRunExecution(preparing.Key, preparing.Epoch, "Reading")!.Run;
        Assert.NotNull(reopened.TryAppendTextTurn(scout.Key, scout.Epoch, AgentMessageRole.Assistant, "The map has two routes."));
        Assert.NotNull(reopened.TryTransitionRun(scout.Key, scout.Epoch, AgentRunStatus.Completed, "Finished"));
        if (link == "other-workspace")
            reopened.UpdateSession(child.Session with { WorkspaceId = new AgentWorkspaceService(reopened).CreateWorkspace("Other").WorkspaceId });
        if (link == "other-parent")
            reopened.UpdateSession(child.Session with { ParentSessionId = reopened.CreateSession("Other", workspaceId: workspace.WorkspaceId).SessionId });
        if (link == "invalid-turn")
        {
            using var db = DurableRunTestScope.OpenDatabase(reopened.DatabasePath);
            using var damage = db.CreateCommand();
            damage.CommandText = "UPDATE AgentSessionInputs SET TurnId = 'broken' WHERE RequestId = $id;";
            damage.Parameters.AddWithValue("$id", scout.Key.RunId.ToString());
            Assert.Equal(1, damage.ExecuteNonQuery());
        }
        if (link == "reused")
        {
            reopened.UpdateSession(child.Session with { ParentRunId = Guid.NewGuid(), ParentRunRevision = 2, ParentToolCallId = "later" });
            var later = reopened.AdmitUserTurn(new(Guid.NewGuid(), child.Session.SessionId, profile.ProfileId, workspace.WorkspaceId,
                "Later task", AgentRunAdmissionKind.Normal, null, new string('b', 64), []));
            var next = reopened.TryBeginAdmittedRunExecution(later.Run.Key, later.Run.Epoch, "Reading")!.Run;
            Assert.NotNull(reopened.TryAppendTextTurn(next.Key, next.Epoch, AgentMessageRole.Assistant, "A later response."));
            Assert.NotNull(reopened.TryTransitionRun(next.Key, next.Epoch, AgentRunStatus.Completed, "Finished"));
        }
        using var delivery = new AgentLocalStore(scope.Context);
        if (!parentStillRunning) delivery.RecoverInterruptedWork();
        if (link is "other-workspace" or "other-parent" or "invalid-turn")
        {
            if (parentStillRunning) Assert.Empty(delivery.DeliverSteers(parent.Key, parent.Epoch, completing: true));
            else
            {
                var next = delivery.SubmitSessionInput(AgentLocalStore.HumanCaller, Guid.NewGuid(), session.SessionId,
                    parent.ProfileId, workspace.WorkspaceId, AgentInputMode.Queue, parent.Key.RunRevision, "Continue without Scout.");
                var admitted = Assert.IsType<AgentUserTurnAdmissionResult>(delivery.AdmitNextQueuedInput());
                Assert.Equal(next.RequestId, admitted.Run.UserTurnId);
                Assert.Equal("Continue without Scout.", admitted.Run.UserMessage);
                Assert.Equal(parent.Key.RunRevision + 1, admitted.Run.Key.RunRevision);
            }
            Assert.Equal(AgentInputState.Cancelled, delivery.GetInputReceipt(AgentLocalStore.BackgroundResultCaller, scout.Key.RunId)!.State);
            if (parentStillRunning) Assert.Equal(parent.Key, delivery.GetLatestRun(session.SessionId)!.Key);
        }
        else
        {
            var message = parentStillRunning ? Assert.Single(delivery.DeliverSteers(parent.Key, parent.Epoch, completing: true))
                : delivery.AdmitNextQueuedInput()!.UserTurn!;
            Assert.Equal(session.SessionId, message.SessionId);
            Assert.Contains("The map has two routes.", Assert.Single(message.Items).TextContent);
            Assert.Equal(parentStillRunning, message.RunId == parent.Key.RunId);
            Assert.Equal(message.RunId, delivery.GetInputReceipt(AgentLocalStore.BackgroundResultCaller, scout.Key.RunId)!.RunId);
            Assert.Contains("Scout", Assert.Single(message.Items).TextContent);
        }
        if (parentStillRunning) Assert.Empty(delivery.DeliverSteers(parent.Key, parent.Epoch, completing: true));
        Assert.Null(delivery.AdmitNextQueuedInput());
        Assert.Equal(link is "reused" or "other-parent" or "invalid-turn" ? 2 : 1,
            delivery.ListLifecycleOutboxEvents().Count(e => e.Kind == AgentLifecycleEventKind.UserTurnAdded));
    }

    [Theory]
    [InlineData("original")]
    [InlineData("other-workspace")]
    [InlineData("other-revision")]
    [InlineData("other-mode")]
    [InlineData("other-profile")]
    [InlineData("other-message")]
    [InlineData("other-delivery")]
    [InlineData("invalid-delivery")]
    [InlineData("other-fingerprint")]
    public void ParentTaskSteersOnlyTheAddressedBusyChildOnce(string link)
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Shared workspace").WorkspaceId;
        var parentSession = store.CreateSession("Director", profileId: "director", workspaceId: workspace);
        var admitted = store.AdmitUserTurn(new(Guid.NewGuid(), parentSession.SessionId, "director", workspace,
            "Delegate the map", AgentRunAdmissionKind.Normal, null, new string('a', 64), []));
        var parent = store.TryBeginAdmittedRunExecution(admitted.Run.Key, admitted.Run.Epoch, "Working")!.Run;
        var now = DateTimeOffset.UtcNow;
        var profile = new AgentProfileRecord("scout", "Scout", null, null, null, null, null, null, now, now);
        var background = StartCall(parent, "launch", "delegate_tasks", """{"background":true,"tasks":[{"prompt":"Read","subagent_type":"scout"}]}""");
        var request = new AgentChildRunRequest(parentSession.SessionId, parent.Key.RunId, parent.Key.RunRevision,
            background.CallId, workspace, null, profile, "Read", "Scout");
        var staged = store.StageChildAdmission(request, 0, background: true);
        var accepted = store.ReadChildAdmissionReceipts(parent.Key, background.CallId)!;
        Assert.Contains(staged.Admission.Run.Key.RunId.ToString("D"), accepted.Content);
        Assert.NotNull(store.TryCompleteToolExecution(parent.Key, parent.Epoch, background.ExecutionId,
            AgentToolExecutionStatus.Completed, accepted, accepted.ErrorCode!));
        var preparing = Assert.Single(store.ListPreparingAdmissions(64));
        var child = store.TryBeginAdmittedRunExecution(preparing.Key, preparing.Epoch, "Inspecting")!.Run;

        const string message = "Trace the upper route instead.";
        var arguments = System.Text.Json.JsonSerializer.Serialize(new { steer_run_id = child.Key.RunId, subagent_type = "scout", prompt = message });
        var steer = StartCall(parent, "follow-up", "task", arguments);
        var followup = request with { ParentToolCallId = steer.CallId, UserMessage = message, AgentKind = AgentDelegationProtocol.ChildSteering };
        Assert.Equal(AgentRunStatus.Failed, store.SteerChild(followup with { ChildProfile = profile with { ProfileId = "builder" } }).Status);
        Assert.Equal(AgentRunStatus.Failed, store.SteerChild(followup with { ParentSessionId = Guid.NewGuid() }).Status);
        Assert.Equal(AgentRunStatus.Failed, store.SteerChild(followup with { UserMessage = "Different instructions" }).Status);
        Assert.Equal(AgentRunStatus.Failed, store.SteerChild(followup with { WorkspaceId = "other" }).Status);
        Assert.Throws<AgentUserTurnAdmissionException>(() => store.StageChildAdmission(followup, 0));
        Assert.Null(store.ReadChildAdmissionReceipts(parent.Key, steer.CallId));
        Assert.Equal(child.Key.SessionId, store.SteerChild(followup).SessionId);
        using var reopened = new AgentLocalStore(scope.Context);
        if (link is not ("original" or "other-workspace"))
        {
            var delivered = link is "other-delivery" or "invalid-delivery" or "other-fingerprint";
            if (delivered)
                Assert.Single(reopened.DeliverSteers(child.Key, child.Epoch, completing: false));
            using var db = DurableRunTestScope.OpenDatabase(reopened.DatabasePath);
            using var damage = db.CreateCommand();
            damage.CommandText = link switch
            {
                "other-revision" => "UPDATE AgentSessionInputs SET ExpectedRunRevision = ExpectedRunRevision + 1 WHERE RequestId = $id;",
                "other-mode" => "UPDATE AgentSessionInputs SET Mode = 'Queue' WHERE RequestId = $id;",
                "other-profile" => "UPDATE AgentSessionInputs SET ProfileId = 'builder' WHERE RequestId = $id;",
                "other-message" => "UPDATE AgentSessionInputs SET Body = 'Different instructions' WHERE RequestId = $id;",
                "other-fingerprint" => "UPDATE AgentSessionInputs SET Fingerprint = hex(zeroblob(32)) WHERE RequestId = $id;",
                "other-delivery" => "UPDATE AgentSessionInputs SET DeliveredRunId = $other WHERE RequestId = $id;",
                "invalid-delivery" => "UPDATE AgentSessionInputs SET DeliveredRunId = 'broken' WHERE RequestId = $id;",
                _ => throw new ArgumentOutOfRangeException(nameof(link)),
            };
            if (link == "other-delivery") damage.Parameters.AddWithValue("$other", parent.Key.RunId.ToString());
            damage.Parameters.AddWithValue("$id", steer.ExecutionId.ToString());
            Assert.Equal(1, damage.ExecuteNonQuery());
            Assert.True(reopened.ReadChildAdmissionReceipts(parent.Key, steer.CallId)!.IsError);
            Assert.Equal(AgentRunStatus.Failed, reopened.SteerChild(followup).Status);
            Assert.Empty(reopened.DeliverSteers(child.Key, child.Epoch, completing: false));
            Assert.Equal(delivered ? AgentInputState.Delivered : AgentInputState.Cancelled,
                reopened.GetInputReceipt(AgentLocalStore.ChildSteerCaller, steer.ExecutionId)!.State);
        }
        else if (link == "other-workspace")
        {
            reopened.UpdateSession(parentSession with { WorkspaceId = new AgentWorkspaceService(reopened).CreateWorkspace("Other").WorkspaceId });
            Assert.Empty(reopened.DeliverSteers(child.Key, child.Epoch, completing: false));
            Assert.Equal(AgentInputState.Cancelled, reopened.GetInputReceipt(AgentLocalStore.ChildSteerCaller, steer.ExecutionId)!.State);
            Assert.Equal(AgentRunStatus.Failed, reopened.SteerChild(followup).Status);
            Assert.True(reopened.ReadChildAdmissionReceipts(parent.Key, steer.CallId)!.IsError);
        }
        else
        {
            Assert.Equal(AgentRunStatus.Running, reopened.SteerChild(followup).Status);
            Assert.False(reopened.ReadChildAdmissionReceipts(parent.Key, steer.CallId)!.IsError);
            var turn = Assert.Single(reopened.DeliverSteers(child.Key, child.Epoch, completing: false));
            Assert.Equal(child.Key.RunId, turn.RunId);
            Assert.Contains(message, Assert.Single(turn.Items).TextContent);
            Assert.False(reopened.ReadChildAdmissionReceipts(parent.Key, steer.CallId)!.IsError);
        }
        Assert.Empty(reopened.DeliverSteers(child.Key, child.Epoch, completing: true));
        Assert.Single(reopened.ListLifecycleOutboxEvents(), row => row.Kind == AgentLifecycleEventKind.UserTurnAdded);
        Assert.Equal(child.Key, reopened.GetLatestRun(child.Key.SessionId)!.Key);
        Assert.NotNull(reopened.TryTransitionRun(child.Key, child.Epoch, AgentRunStatus.Completed, "Finished"));
        var next = reopened.AdmitUserTurn(new(Guid.NewGuid(), child.Key.SessionId, profile.ProfileId, workspace,
            "Later task", AgentRunAdmissionKind.Normal, null, new string('b', 64), []));
        var stale = StartCall(parent, "stale", "task", arguments);
        Assert.Equal(AgentRunStatus.Failed, reopened.SteerChild(followup with { ParentToolCallId = stale.CallId }).Status);
        Assert.Equal(next.Run.Key, reopened.GetLatestRun(child.Key.SessionId)!.Key);
        Assert.Null(reopened.ReadChildAdmissionReceipts(parent.Key, stale.CallId));
        Assert.Equal(link != "original", reopened.ReadChildAdmissionReceipts(parent.Key, steer.CallId)!.IsError);

        AgentToolExecutionRecord StartCall(AgentDurableRunRecord run, string callId, string toolId, string json)
        {
            var preparation = Prepare(callId, toolId, json, toolId == "delegate_tasks", AgentDelegationProtocol.SubagentsPackage);
            var execution = Assert.Single(store.TryPrepareToolExecutions(run.Key, run.Epoch, [preparation])!).Execution;
            return store.TryStartToolExecution(run.Key, run.Epoch, execution.ExecutionId, execution.InvocationFingerprint)!.Execution;
        }
    }

    private static void VerifyCommittedJoin(AgentLocalStore restarted, AgentDurableRunRecord run,
        AgentUserTurnAdmissionResult first, AgentUserTurnAdmissionResult second)
    {
        Assert.Equal(2, restarted.ListPreparingAdmissions(64).Count);
        Assert.Empty(restarted.ListParentsWithFinishedChildren());
        var waiting = restarted.GetRun(run.Key.RunId)!;
        Assert.Equal(AgentDurableRunStatus.WaitingForChildren, waiting.Status);
        Assert.Equal(AgentRunStatus.Running, restarted.GetLatestCheckpoint(run.Key.SessionId)!.Status);
        var slots = Assert.IsType<AgentChildJoinRunSuspension>(waiting.Suspension).OutstandingTasks;
        AgentChildJoinTransitionResult Complete(AgentChildJoinTask task) => restarted.CompleteChildJoinTask(
            run.Key, restarted.GetRun(run.Key.RunId)!.Epoch, waiting.ContinuationToken!, task);
        Assert.False(Complete(slots[0]).IsAccepted);
        foreach (var admitted in new[] { first, second })
        {
            var child = restarted.GetRun(admitted.Run.Key.RunId)!;
            var started = restarted.TryTransitionRun(child.Key, child.Epoch, AgentRunStatus.Running, "Working")!;
            Assert.NotNull(restarted.TryTransitionRun(child.Key, started.Run.Epoch, AgentRunStatus.Completed, "Done"));
            Assert.Equal(run.Key, Assert.Single(restarted.ListParentsWithFinishedChildren()).Key);
            var task = Assert.Single(slots, t => t.ChildSessionId == child.Key.SessionId);
            Assert.False(Complete(task with { AdmissionSlot = 1 - task.AdmissionSlot }).IsAccepted);
            Assert.False(Complete(task with { AdmissionSlot = -1 }).IsAccepted);
            Assert.False(Complete(task with { ChildRunRevision = child.Key.RunRevision + 1 }).IsAccepted);
            var recorded = Complete(task with { Title = "Untrusted title" });
            Assert.True(recorded.IsAccepted);
            var result = Assert.Single(recorded.Suspension!.CompletedTasks, x => x.ChildSessionId == task.ChildSessionId);
            Assert.Equal(AgentRunStatus.Completed, result.Status);
            Assert.Equal("Done", result.Content);
            Assert.Equal("Engineer", result.Title);
            Assert.False(Complete(task).IsAccepted);
            Assert.Empty(restarted.ListParentsWithFinishedChildren());
        }
        restarted.RecoverInterruptedWork();
        Assert.Single(restarted.ListDispatchableParentContinuationWork());
        Assert.Empty(restarted.ListPreparingAdmissions(64));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void EndingWaitingParent_FencesChildAndKeepsReceiptAcrossSessionReuse(bool stop, bool startChild)
    {
        using var scope = DurableRunTestScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var (session, parent, running) = CreateRunningRun(store);
        var now = DateTimeOffset.UtcNow;
        var profile = new AgentProfileRecord("engineer", "Engineer", null, null, null, null, null, null, now, now);
        var request = new AgentChildRunRequest(session.SessionId, parent.Key.RunId, parent.Key.RunRevision, "first",
            session.WorkspaceId!, "game", profile, "Inspect the game.", "Engineer");
        AgentToolExecutionRecord StartTask(AgentDurableRunRecord run, string callId)
        {
            var execution = Assert.Single(store.TryPrepareToolExecutions(run.Key, run.Epoch,
                [Prepare(callId, "task", "{}", false, "younics.ai.agent.subagents")])!).Execution;
            Assert.NotNull(store.TryStartToolExecution(run.Key, run.Epoch, execution.ExecutionId, execution.InvocationFingerprint));
            return execution;
        }

        var first = StartTask(running.Run, "first");
        var child = store.StageChildAdmission(request, 0);
        var join = new AgentChildJoinRunSuspension(Guid.NewGuid(), "task", "{}",
            [new(child.Session.SessionId, "first", "Engineer", 0)], []);
        var receipt = store.ReadChildAdmissionReceipts(parent.Key, "first")!;
        Assert.NotNull(store.SuspendRunAndCompleteToolExecution(parent.Key, running.Run.Epoch, join, receipt.Summary,
            first.ExecutionId, receipt, "child-suspension-durable"));
        var queued = Assert.Single(store.ListPreparingAdmissions(64));
        if (startChild)
        {
            var active = store.TryBeginAdmittedRunExecution(queued.Key, queued.Epoch, "Working.")!.Run;
            var patch = Assert.Single(store.TryPrepareToolExecutions(active.Key, active.Epoch,
                [Prepare("patch", "apply_patch", "{}", false, "younics.ai.agent.tools.files")])!).Execution;
            Assert.NotNull(store.TryStartToolExecution(active.Key, active.Epoch, patch.ExecutionId, patch.InvocationFingerprint));
        }
        if (stop)
            Assert.NotNull(store.TryStopRunAndActivePermissions(parent.Key, store.GetRun(parent.Key.RunId)!.Epoch, "User stopped."));
        var admission = store.AdmitUserTurn(new(Guid.NewGuid(), session.SessionId, "profile", session.WorkspaceId!,
            "Continue manually.", AgentRunAdmissionKind.Normal, null, new string('a', 64), []));
        Assert.Null(store.TryBeginAdmittedRunExecution(queued.Key, queued.Epoch, "Stale dispatch"));
        Assert.Empty(store.ListDispatchableParentContinuationWork());
        Assert.Empty(store.ListParentsWithFinishedChildren());
        var expected = stop ? AgentRunStatus.Stopped : AgentRunStatus.Interrupted;
        Assert.Equal(expected, store.GetLatestCheckpoint(child.Session.SessionId)!.Status);
        if (startChild)
            Assert.Equal(AgentToolExecutionStatus.Ambiguous, Assert.Single(store.ListToolExecutions(child.Session.SessionId)).Status);

        var later = store.TryBeginAdmittedRunExecution(admission.Run.Key, admission.Run.Epoch, "New run.")!.Run;
        var second = StartTask(later, "second");
        var reused = store.StageChildAdmission(request with
        {
            ParentRunId = later.Key.RunId, ParentRunRevision = later.Key.RunRevision, ParentToolCallId = "second",
        }, 0);
        Assert.Equal(child.Session.SessionId, reused.Session.SessionId);
        Assert.Equal(queued.Key.RunRevision + 1, reused.Admission.Run.Key.RunRevision);
        var history = store.ReadRecordedDelegation(first.ExecutionId);
        var previousLink = Assert.Single(history.Children);
        Assert.Equal(queued.Key.RunRevision, previousLink.RunRevision);
        Assert.Equal(expected, previousLink.Status);
        if (!stop && startChild) Assert.Contains("apply_patch: Ambiguous", history.Description);
        Assert.Equal(reused.Admission.Run.Key.RunRevision, Assert.Single(store.ReadRecordedDelegation(second.ExecutionId).Children).RunRevision);
    }

    [Fact]
    public void ReadOnlyCacheHit_CanCompleteFromPreparedButMutationCannot()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [
                Prepare("read-call", "read_file", "{}", isReadOnly: true),
                Prepare("write-call", "write_file", "{}", isReadOnly: false),
            ])!;

        Assert.NotNull(store.TryCompleteToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared[0].Execution.ExecutionId,
            AgentToolExecutionStatus.Completed,
            new AgentToolResult("read_file", "Reused safe result."),
            "read-only-cache-hit",
            allowPreparedReadOnlyCompletion: true));
        Assert.Null(store.TryCompleteToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared[1].Execution.ExecutionId,
            AgentToolExecutionStatus.Completed,
            new AgentToolResult("write_file", "Must not complete."),
            "cache-hit",
            allowPreparedReadOnlyCompletion: true));
        Assert.Equal(
            AgentToolExecutionStatus.Prepared,
            store.ListToolExecutions(session.SessionId).Single(item => item.CallId == "write-call").Status);
    }

    [Fact]
    public void TerminalRun_FailsPreparedAndMarksStartedAmbiguousWithPairedResults()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [
                Prepare("started-call", "mutate", "{}", isReadOnly: false),
                Prepare("prepared-call", "read", "{}", isReadOnly: true),
            ])!;
        Assert.NotNull(store.TryStartToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared[0].Execution.ExecutionId,
            prepared[0].Execution.InvocationFingerprint));
        Assert.Null(store.TryTransitionRun(
            run.Key,
            running.Run.Epoch,
            AgentRunStatus.Completed,
            "Must reject open calls."));

        var interrupted = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            running.Run.Epoch,
            AgentRunStatus.Interrupted,
            "Interrupted."));

        Assert.Equal(2, interrupted.ToolResultTurns.Count);
        var executions = store.ListToolExecutions(session.SessionId).ToDictionary(item => item.CallId);
        Assert.Equal(AgentToolExecutionStatus.Ambiguous, executions["started-call"].Status);
        Assert.Equal(AgentToolExecutionStatus.Failed, executions["prepared-call"].Status);
        Assert.Contains("may have occurred", executions["started-call"].OutcomeSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            2,
            store.ListTurns(session.SessionId).Count(turn => turn.Kind == AgentTurnKind.ToolResult));
    }

    [Fact]
    public void StartupRecovery_IsIdempotentAndDoesNotReplayStartedExecution()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{}", isReadOnly: false)])!);
        Assert.NotNull(store.TryStartToolExecution(
            run.Key,
            running.Run.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();
        var execution = Assert.Single(recovered.ListToolExecutions(session.SessionId));
        Assert.Equal(AgentToolExecutionStatus.Ambiguous, execution.Status);
        Assert.Equal(AgentDurableRunStatus.Interrupted, recovered.GetRun(run.Key.RunId)?.Status);
        Assert.Single(recovered.ListTurns(session.SessionId), turn => turn.Kind == AgentTurnKind.ToolResult);

        var recoveredAgain = new AgentLocalStore(scope.Context);
        recoveredAgain.RecoverRuntimeState();
        Assert.Equal(AgentToolExecutionStatus.Ambiguous, Assert.Single(recoveredAgain.ListToolExecutions(session.SessionId)).Status);
        Assert.Single(recoveredAgain.ListTurns(session.SessionId), turn => turn.Kind == AgentTurnKind.ToolResult);
    }

    [Fact]
    public void StartupRecovery_PreservesPreparedPermissionSuspension()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{}", isReadOnly: false)])!);
        var request = new AgentPendingPermissionRequestRecord(
            "request-1",
            session.SessionId,
            run.Key.RunId,
            run.Key.RunRevision,
            "profile",
            Guid.NewGuid(),
            "message",
            "call-1",
            "test.action",
            "test.boundary",
            "Approve mutation",
            "mutate",
            "{}",
            null,
            null,
            "workspace",
            null,
            null,
            null,
            true,
            DateTimeOffset.UtcNow,
            ExecutionFingerprint: new string('a', 64),
            ExecutionSnapshotJson: "{}")
        {
            ToolExecutionId = prepared.Execution.ExecutionId,
        };
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        Assert.Equal(AgentToolExecutionStatus.Prepared, Assert.Single(recovered.ListToolExecutions(session.SessionId)).Status);
        Assert.Equal(AgentPendingPermissionStatus.Pending, recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.Status);
        Assert.Equal(AgentDurableRunStatus.WaitingForApproval, recovered.GetRun(run.Key.RunId)?.Status);
        Assert.DoesNotContain(recovered.ListTurns(session.SessionId), turn => turn.Kind == AgentTurnKind.ToolResult);
    }

    [Fact]
    public void StartupRecovery_PreservesUnconsumedClaimForPreparedPermission()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{}", isReadOnly: false)])!);
        var request = CreatePermissionRequest(session, run, prepared.Execution);
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));
        Assert.True(store.TryClaimPendingPermissionRequest(session.SessionId, request.RequestId).IsClaimed);

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        Assert.Equal(
            AgentPendingPermissionStatus.Claimed,
            recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.Status);
        Assert.Equal(
            AgentToolExecutionStatus.Prepared,
            recovered.GetToolExecution(prepared.Execution.ExecutionId)?.Status);
        Assert.Equal(AgentDurableRunStatus.WaitingForApproval, recovered.GetRun(run.Key.RunId)?.Status);
        Assert.DoesNotContain(recovered.ListTurns(session.SessionId), turn => turn.Kind == AgentTurnKind.ToolResult);
    }

    [Fact]
    public void StartupRecovery_ConsumedApprovalBeforeDispatchFailsPreparedExecutionDefinitively()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{}", isReadOnly: false)])!);
        var request = CreatePermissionRequest(session, run, prepared.Execution);
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));
        var claimed = Assert.IsType<AgentPendingPermissionRequestRecord>(
            store.TryClaimPendingPermissionRequest(session.SessionId, request.RequestId).Request);
        var suspendedRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        Assert.NotNull(store.ResumeClaimedPermissionRequest(claimed, suspendedRun.Epoch));
        Assert.True(store.CommitClaimedPermissionApproval(
            session.SessionId,
            request.RequestId,
            claimed.ClaimToken!));
        Assert.Equal(
            AgentToolExecutionStatus.Prepared,
            store.GetToolExecution(prepared.Execution.ExecutionId)?.Status);
        Assert.Null(store.GetPermissionRequest(session.SessionId, request.RequestId)?.ExecutionStartedAtUtc);

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        var execution = Assert.IsType<AgentToolExecutionRecord>(
            recovered.GetToolExecution(prepared.Execution.ExecutionId));
        Assert.Equal(AgentToolExecutionStatus.Failed, execution.Status);
        Assert.Null(execution.StartedAtUtc);
        Assert.Equal("tool-not-dispatched", execution.OutcomeCode);
        Assert.Equal(
            AgentPendingPermissionStatus.Failed,
            recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.Status);
        Assert.DoesNotContain(
            "ambiguous",
            recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.DecisionSummary ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StartupRecovery_ApprovedDispatchRemainsAmbiguous()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{}", isReadOnly: false)])!);
        var request = CreatePermissionRequest(session, run, prepared.Execution);
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));
        var claimed = Assert.IsType<AgentPendingPermissionRequestRecord>(
            store.TryClaimPendingPermissionRequest(session.SessionId, request.RequestId).Request);
        var suspendedRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        Assert.NotNull(store.ResumeClaimedPermissionRequest(claimed, suspendedRun.Epoch));
        Assert.True(store.CommitClaimedPermissionApproval(
            session.SessionId,
            request.RequestId,
            claimed.ClaimToken!));
        var resumedRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        Assert.NotNull(store.TryStartToolExecution(
            run.Key,
            resumedRun.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        Assert.Equal(
            AgentToolExecutionStatus.Ambiguous,
            recovered.GetToolExecution(prepared.Execution.ExecutionId)?.Status);
        Assert.Equal(
            AgentPendingPermissionStatus.Failed,
            recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.Status);
        Assert.Contains(
            "ambiguous",
            recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.DecisionSummary,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LinkedPermissionCompletion_PreservesOwnerAcrossRestartAndCommitsResultTogether()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare(
                "call-1",
                "mutate",
                "{}",
                isReadOnly: false,
                ownerPackageId: "younics.ai.agent.tools.files")])!);
        var request = CreatePermissionRequest(session, run, prepared.Execution);
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));
        var restarted = new AgentLocalStore(scope.Context);
        var claimed = Assert.IsType<AgentPendingPermissionRequestRecord>(
            restarted.TryClaimPendingPermissionRequest(session.SessionId, request.RequestId).Request);
        var suspendedRun = Assert.IsType<AgentDurableRunRecord>(restarted.GetRun(run.Key.RunId));
        Assert.NotNull(restarted.ResumeClaimedPermissionRequest(claimed, suspendedRun.Epoch));
        Assert.True(restarted.CommitClaimedPermissionApproval(
            session.SessionId,
            request.RequestId,
            claimed.ClaimToken!));
        var resumedRun = Assert.IsType<AgentDurableRunRecord>(restarted.GetRun(run.Key.RunId));
        Assert.Null(restarted.GetPermissionRequest(session.SessionId, request.RequestId)?.ExecutionStartedAtUtc);
        Assert.NotNull(restarted.TryStartToolExecution(
            run.Key,
            resumedRun.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));

        var completion = restarted.TryCompleteToolExecution(
            run.Key,
            resumedRun.Epoch,
            prepared.Execution.ExecutionId,
            AgentToolExecutionStatus.Completed,
            new AgentToolResult("mutate", "Mutation completed.", Content: "done"),
            "tool-completed",
            permissionRequest: claimed,
            permissionStatus: AgentPendingPermissionStatus.Executed);

        Assert.NotNull(completion);
        var persistedPermission = Assert.IsType<AgentPendingPermissionRequestRecord>(
            restarted.GetPermissionRequest(session.SessionId, request.RequestId));
        Assert.Equal(AgentPendingPermissionStatus.Executed, persistedPermission.Status);
        Assert.Null(persistedPermission.ExecutionStartedAtUtc);
        Assert.Equal(
            AgentToolExecutionStatus.Completed,
            restarted.GetToolExecution(prepared.Execution.ExecutionId)?.Status);
        var resultItem = Assert.Single(
            restarted.ListTurns(session.SessionId).SelectMany(turn => turn.Items),
            item => item.ToolExecutionId == prepared.Execution.ExecutionId
                    && item.Kind == AgentTurnItemKind.ToolResult);
        Assert.Equal("younics.ai.agent.tools.files", resultItem.ToolOwnerPackageId);
    }

    [Fact]
    public void StartupRecovery_ReconcilesTerminalLedgerWithClaimedPermission()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{}", isReadOnly: false)])!);
        var request = CreatePermissionRequest(session, run, prepared.Execution);
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));
        var claimed = Assert.IsType<AgentPendingPermissionRequestRecord>(
            store.TryClaimPendingPermissionRequest(session.SessionId, request.RequestId).Request);
        var suspendedRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        Assert.NotNull(store.ResumeClaimedPermissionRequest(claimed, suspendedRun.Epoch));
        Assert.True(store.CommitClaimedPermissionApproval(
            session.SessionId,
            request.RequestId,
            claimed.ClaimToken!));
        var resumedRun = Assert.IsType<AgentDurableRunRecord>(store.GetRun(run.Key.RunId));
        Assert.NotNull(store.TryStartToolExecution(
            run.Key,
            resumedRun.Epoch,
            prepared.Execution.ExecutionId,
            prepared.Execution.InvocationFingerprint));
        Assert.NotNull(store.TryCompleteToolExecution(
            run.Key,
            resumedRun.Epoch,
            prepared.Execution.ExecutionId,
            AgentToolExecutionStatus.Completed,
            new AgentToolResult("mutate", "Mutation completed."),
            "tool-completed"));
        Assert.Equal(
            AgentPendingPermissionStatus.Claimed,
            store.GetPermissionRequest(session.SessionId, request.RequestId)?.Status);

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        Assert.Equal(
            AgentPendingPermissionStatus.Executed,
            recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.Status);
        Assert.Equal(AgentDurableRunStatus.Interrupted, recovered.GetRun(run.Key.RunId)?.Status);
        Assert.Equal(
            AgentToolExecutionStatus.Completed,
            recovered.GetToolExecution(prepared.Execution.ExecutionId)?.Status);
        Assert.Single(recovered.ListTurns(session.SessionId), turn => turn.Kind == AgentTurnKind.ToolResult);
    }

    [Fact]
    public void PermissionLink_RejectsDifferentInvocationArguments()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{\"value\":1}", isReadOnly: false)])!);
        var request = CreatePermissionRequest(
            session,
            run,
            prepared.Execution,
            argumentsJson: "{\"value\":2}");

        Assert.Throws<InvalidOperationException>(() =>
            store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));
        Assert.Empty(store.ListPendingPermissionRequests(session.SessionId));
        Assert.Equal(AgentDurableRunStatus.Running, store.GetRun(run.Key.RunId)?.Status);
    }

    [Fact]
    public void StartupRecovery_TerminalizesPreparedExecutionForMalformedPermissionSuspension()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "mutate", "{}", isReadOnly: false)])!);
        var request = new AgentPendingPermissionRequestRecord(
            "request-1",
            session.SessionId,
            run.Key.RunId,
            run.Key.RunRevision,
            "profile",
            Guid.NewGuid(),
            "message",
            "call-1",
            "test.action",
            "test.boundary",
            "Approve mutation",
            "mutate",
            "{}",
            null,
            null,
            "workspace",
            null,
            null,
            null,
            true,
            DateTimeOffset.UtcNow,
            ExecutionFingerprint: string.Empty,
            ExecutionSnapshotJson: string.Empty)
        {
            ToolExecutionId = prepared.Execution.ExecutionId,
        };
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));

        var recovered = new AgentLocalStore(scope.Context);
        recovered.RecoverRuntimeState();

        Assert.Equal(
            AgentToolExecutionStatus.Failed,
            Assert.Single(recovered.ListToolExecutions(session.SessionId)).Status);
        Assert.Equal(
            AgentPendingPermissionStatus.Failed,
            recovered.GetPermissionRequest(session.SessionId, request.RequestId)?.Status);
        Assert.Equal(AgentDurableRunStatus.Interrupted, recovered.GetRun(run.Key.RunId)?.Status);
        Assert.Single(recovered.ListTurns(session.SessionId), turn => turn.Kind == AgentTurnKind.ToolResult);
    }

    [Fact]
    public void PermissionDenial_TerminalizesEveryPreparedExecutionInRun()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var (session, run, running) = CreateRunningRun(store);
        var prepared = store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [
                Prepare("permission-call", "mutate", "{}", isReadOnly: false),
                Prepare("later-call", "read", "{}", isReadOnly: true),
            ])!;
        var request = new AgentPendingPermissionRequestRecord(
            "request-1",
            session.SessionId,
            run.Key.RunId,
            run.Key.RunRevision,
            "profile",
            Guid.NewGuid(),
            "message",
            "permission-call",
            "test.action",
            "test.boundary",
            "Approve mutation",
            "mutate",
            "{}",
            null,
            null,
            "workspace",
            null,
            null,
            null,
            true,
            DateTimeOffset.UtcNow,
            ExecutionFingerprint: new string('a', 64),
            ExecutionSnapshotJson: "{}")
        {
            ToolExecutionId = prepared[0].Execution.ExecutionId,
        };
        Assert.NotNull(store.SavePendingPermissionRequestAndSuspendRun(request, running.Run.Epoch));

        var denied = store.TryDenyPendingPermissionRequest(
            session.SessionId,
            request.RequestId,
            "Permission denied.");

        Assert.True(denied.IsDecided);
        Assert.All(
            store.ListToolExecutions(session.SessionId),
            execution => Assert.Equal(AgentToolExecutionStatus.Failed, execution.Status));
        Assert.Equal(
            2,
            store.ListTurns(session.SessionId).Count(turn => turn.Kind == AgentTurnKind.ToolResult));
        Assert.Single(denied.Finalization?.ToolResultTurns ?? []);
    }

    [Fact]
    public void TranscriptRollbackRetainsLedgerAndFullSessionDeletionRemovesIt()
    {
        using var scope = DurableRunTestScope.Create();
        var store = new AgentLocalStore(scope.Context);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Ledger rollback");
        var session = store.CreateSession("Session", workspaceId: workspace.WorkspaceId);
        var anchor = store.AppendUserTurn(session.SessionId, AgentMessageRole.User, "request", []);
        var run = store.ReserveRun(session.SessionId, "profile", "request");
        var running = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Running."));
        Assert.Single(store.TryPrepareToolExecutions(
            run.Key,
            running.Run.Epoch,
            [Prepare("call-1", "read", "{}", isReadOnly: true)])!);

        store.RollbackTranscript(session.SessionId, anchor.TurnId);

        Assert.Single(store.ListToolExecutions(session.SessionId));
        Assert.Empty(store.ListTurns(session.SessionId));
        store.DeleteSessionTree(session.SessionId);
        Assert.Empty(store.ListToolExecutions(session.SessionId));
    }

    [Fact]
    public async Task TranscriptIdentityAndUiPreferExecutionIdAndKeepAmbiguousDetailsLazy()
    {
        var executionId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var item = new AgentTurnItemRecord(
            Guid.NewGuid(),
            turnId,
            0,
            AgentTurnItemKind.ToolResult,
            "Unknown outcome",
            "reused-call-id",
            "mutate",
            "{}",
            "Effects may have occurred.",
            null,
            null,
            false,
            true,
            "tool-execution-ambiguous",
            null)
        {
            ToolExecutionId = executionId,
            ToolExecutionStatus = AgentToolExecutionStatus.Ambiguous,
        };
        var turn = new AgentTurnRecord(
            turnId,
            Guid.NewGuid(),
            AgentMessageRole.Tool,
            AgentTurnKind.ToolResult,
            [item],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        var other = item with { ToolExecutionId = Guid.NewGuid() };

        Assert.NotEqual(
            CorePresentation.TranscriptRowProjector<AgentTranscriptRowViewModel>.DescribeTool(
                AgentRoleBoundary.As<AppModels.AgentTurnRecord>(turn), AgentRoleBoundary.As<AppModels.AgentTurnItemRecord>(item)).AnchorKey,
            CorePresentation.TranscriptRowProjector<AgentTranscriptRowViewModel>.DescribeTool(
                AgentRoleBoundary.As<AppModels.AgentTurnRecord>(turn), AgentRoleBoundary.As<AppModels.AgentTurnItemRecord>(other)).AnchorKey);
        using var row = TranscriptToolTestHarness.CreateAgentRow(
            turn,
            item,
            new AgentToolPresentationService());
        Assert.Equal("Failed", row.StatusText);
        Assert.False(row.IsExpanded);
        Assert.False(row.HasMaterializedDetails);

        var details = await TranscriptToolTestHarness.ExpandAsync(row);

        Assert.True(details.HasAmbiguousWarning);
        Assert.Contains("may have occurred", details.AmbiguousWarningText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("did not retry", details.AmbiguousWarningText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TranscriptPresentation_MapsLedgerEvidenceToThreeVisualStates()
    {
        var turnId = Guid.NewGuid();
        var turn = new AgentTurnRecord(
            turnId,
            Guid.NewGuid(),
            AgentMessageRole.Assistant,
            AgentTurnKind.ToolCall,
            [],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        var legacyItem = new AgentTurnItemRecord(
            Guid.NewGuid(),
            turnId,
            0,
            AgentTurnItemKind.ToolCall,
            null,
            "legacy-call",
            "read_file",
            "{}",
            null,
            null,
            null,
            false,
            false,
            null,
            null);
        var legacyProjection = CorePresentation.TranscriptRowProjector<AgentTranscriptRowViewModel>
            .DescribeTool(AgentRoleBoundary.As<AppModels.AgentTurnRecord>(turn), AgentRoleBoundary.As<AppModels.AgentTurnItemRecord>(legacyItem));
        using var legacyRow = TranscriptToolTestHarness.CreateAgentRow(
            turn,
            legacyItem,
            new AgentToolPresentationService());

        Assert.Equal("Running", legacyProjection.StatusText);
        Assert.Equal("◷", legacyProjection.StatusIconText);
        Assert.Equal("Running", legacyRow.StatusText);
        Assert.True(legacyRow.IsRunning);

        foreach (var status in Enum.GetValues<AgentToolExecutionStatus>())
        {
            var item = legacyItem with
            {
                ToolExecutionId = Guid.NewGuid(),
                ToolExecutionStatus = status,
            };
            var projection = CorePresentation.TranscriptRowProjector<AgentTranscriptRowViewModel>
                .DescribeTool(AgentRoleBoundary.As<AppModels.AgentTurnRecord>(turn), AgentRoleBoundary.As<AppModels.AgentTurnItemRecord>(item));
            Assert.Equal(status switch
            {
                AgentToolExecutionStatus.Prepared or AgentToolExecutionStatus.Started => "Running",
                AgentToolExecutionStatus.Completed => "Completed",
                _ => "Failed",
            }, projection.StatusText);
            Assert.Equal(
                status is AgentToolExecutionStatus.Failed or AgentToolExecutionStatus.Ambiguous
                    ? CorePresentation.TranscriptProjectedRowKind.Error
                    : CorePresentation.TranscriptProjectedRowKind.ToolCall,
                projection.Kind);
            Assert.Equal(
                status switch
                {
                    AgentToolExecutionStatus.Completed => "✓",
                    AgentToolExecutionStatus.Started or AgentToolExecutionStatus.Prepared => "◷",
                    _ => "!",
                },
                projection.StatusIconText);
        }

        var durableSuspension = legacyItem with
        {
            Kind = AgentTurnItemKind.ToolResult,
            IsError = true,
            ToolExecutionId = Guid.NewGuid(),
            ToolExecutionStatus = AgentToolExecutionStatus.Completed,
        };
        Assert.Equal(
            CorePresentation.TranscriptProjectedRowKind.ToolResult,
            CorePresentation.TranscriptRowProjector<AgentTranscriptRowViewModel>
                .DescribeTool(AgentRoleBoundary.As<AppModels.AgentTurnRecord>(turn), AgentRoleBoundary.As<AppModels.AgentTurnItemRecord>(durableSuspension)).Kind);
    }

    private static AgentToolExecutionPreparation Prepare(
        string callId,
        string toolId,
        string argumentsJson,
        bool isReadOnly,
        string? ownerPackageId = null,
        string? toolSchemaId = null,
        string? toolSchemaVersion = null,
        string? executionTargetOwnerPackageId = null)
        => new(
            new AgentToolCallRequest(callId, toolId, argumentsJson),
            isReadOnly,
            AgentToolInvocationFingerprint.Create(toolId, argumentsJson),
            ownerPackageId,
            toolSchemaId,
            toolSchemaVersion,
            executionTargetOwnerPackageId);

    private static AgentPendingPermissionRequestRecord CreatePermissionRequest(
        AgentSessionRecord session,
        AgentDurableRunRecord run,
        AgentToolExecutionRecord execution,
        string argumentsJson = "{}")
        => new(
            Guid.NewGuid().ToString("N"),
            session.SessionId,
            run.Key.RunId,
            run.Key.RunRevision,
            "profile",
            Guid.NewGuid(),
            "message",
            execution.CallId,
            "test.action",
            "test.boundary",
            "Approve mutation",
            execution.ToolId,
            argumentsJson,
            null,
            null,
            "workspace",
            null,
            null,
            null,
            true,
            DateTimeOffset.UtcNow,
            ExecutionFingerprint: new string('a', 64),
            ExecutionSnapshotJson: "{}")
        {
            ToolExecutionId = execution.ExecutionId,
        };

    private static (AgentSessionRecord Session, AgentDurableRunRecord Run, AgentRunTransitionResult Running)
        CreateRunningRun(AgentLocalStore store)
    {
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Tool ledger tests");
        var session = store.CreateSession("Session", workspaceId: workspace.WorkspaceId);
        var run = store.ReserveRun(session.SessionId, "profile", "message");
        var running = Assert.IsType<AgentRunTransitionResult>(store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Running."));
        return (session, run, running);
    }
}
