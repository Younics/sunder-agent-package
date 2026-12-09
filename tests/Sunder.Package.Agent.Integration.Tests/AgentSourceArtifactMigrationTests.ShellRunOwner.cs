using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Services.BehaviorLoops;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.TestSupport;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    private static async Task VerifyRunOwnedShell(string root, AgentWorkspaceRecord workspace, AgentWorkspaceBindingRecord binding,
        RegressionTestRpcState state, FilesTargetProbe target)
    {
        using var package = RegressionTestPackageScope.Create();
        var owner = new TestPackageContext("younics.ai.agent", package.RootPath, storage: package.Context.Storage,
            version: CurrentContractInventory.PackageVersionFor("younics.ai.agent"));
        var generated = CreateGeneratedWorker(typeof(AgentSessionService).Assembly, owner, new RegressionTestRpcClient(state, owner.PackageId));
        await using var lifetime = generated.Lifetime;
        var services = generated.Services;
        var sessions = services.GetRequiredService<AgentSessionService>();
        var active = services.GetRequiredService<AgentActiveRunRegistry>();
        var inputs = services.GetRequiredService<AgentUserMessageRunCoordinator>();
        var stops = services.GetRequiredService<AgentRunStopCoordinator>();
        var store = services.GetRequiredService<AgentLocalStore>();
        store.SaveWorkspaceAggregate(workspace, workspace.Paths!, [], binding);
        workspace = store.GetWorkspace(workspace.WorkspaceId)!;
        var profile = Assert.Single(store.ListProfiles()) with { SelectableCapabilityAssignments = [new("tool", "shell", "shell")] };
        store.SaveProfile(profile);
        services.GetRequiredService<AgentPermissionService>().SaveOverride("shell.execute", "selected-execution-target", AgentPermissionDecision.Allow);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var (session, run, loop) = Start("Steer a shell command", runCancellation, callerOwned: false);

        string BlockingCommand(string marker) => OperatingSystem.IsWindows()
            ? $"echo launch>>{marker} & powershell.exe -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 60\""
            : $"echo launch >> {marker}; exec sleep 60";
        var initialStarts = target.Calls.Count(item => item.Method == "start-command");
        var call = new AgentToolCallRequest("shell-with-steering", "shell", JsonSerializer.Serialize(new
            { command = BlockingCommand("owned-live-launch"), foregroundWaitSeconds = 60, timeoutSeconds = 50 }));
        var gate = target.BlockCommandStart = new FilesCallGate();
        target.LoseCommandStartReply = true;
        var work = loop.InvokeToolAsync(call, null, runCancellation.Token).AsTask();
        try
        {
            if (await Task.WhenAny(gate.Started.Task, work).WaitAsync(token) == work)
                Assert.Fail("Shell returned before Agent dispatched Start: " + JsonSerializer.Serialize(await work));
            var prefix = $"run.shell-command.v1.{session.SessionId:N}.";
            var key = Assert.Single(await owner.Storage.State.ListKeysAsync(prefix, token));
            var reservation = target.Calls.Last(item => item.Method == "reserve-command").Response;
            var ticket = reservation.GetProperty("ticketId").GetGuid();
            Assert.Contains(ticket.ToString(), await owner.Storage.State.GetValueAsync(key, token), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(root, "owned-live-launch")));
            gate.Release.TrySetResult();
            await Until(() => File.Exists(Path.Combine(root, "owned-live-launch")), work);
            var queue = await Input(AgentRunCommandKind.Queue, "For the next turn");
            var reads = target.Calls.Count(item => item.Method == "read-command");
            await Until(() => target.Calls.Count(item => item.Method == "read-command") >= reads + 2, work);
            Assert.False(work.IsCompleted);
            Assert.Null(store.GetTurn(queue.RequestId));
            var steer = await Input(AgentRunCommandKind.Steer, "Inspect the running command");
            var outcome = await work.WaitAsync(token);
            Assert.Equal(AgentToolCallOutcomeKind.Executed, outcome.Kind);
            Assert.False(outcome.Result!.IsError, outcome.Result.Content);
            Assert.NotNull(outcome.Result.StructuredPayloadJson);
            using var receipt = JsonDocument.Parse(outcome.Result.StructuredPayloadJson);
            Assert.Equal(key, prefix + receipt.RootElement.GetProperty("commandId").GetGuid().ToString("N"));
            Assert.Null(store.GetTurn(steer.RequestId));
            Assert.True(loop.DeliverSteers(completing: false));
            Assert.Equal(AgentInputState.Delivered, store.GetInputReceipt(AgentLocalStore.HumanCaller, steer.RequestId)!.State);
            Assert.Equal(ticket, target.Calls.Last(item => item.Method == "start-command").Request.GetProperty("ticketId").GetGuid());
            Assert.DoesNotContain(ticket.ToString(), JsonSerializer.Serialize(sessions.ListTurns(session.SessionId)), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(initialStarts + 1, target.Calls.Count(item => item.Method == "start-command"));
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "owned-live-launch"), token));

            // The tool and turn have both returned. A fresh Agent composition can
            // still stop that ticket from the persisted owner record between turns.
            Assert.Equal(AgentRunStatus.Completed, loop.SaveCheckpoint(AgentRunStatus.Completed, "Finished the turn").Status);
            active.Complete(session.SessionId, run.Key.RunId, run.Key.RunRevision);
            var reopened = CreateGeneratedWorker(typeof(AgentSessionService).Assembly, owner, new RegressionTestRpcClient(state, owner.PackageId));
            await using var reopenedLifetime = reopened.Lifetime;
            Assert.Equal(AgentRunStatus.Completed, (await reopened.Services.GetRequiredService<AgentRunStopCoordinator>()
                .StopAsync(session.SessionId))!.Status);
            Assert.Contains(target.Calls, item => item.Method == "cancel-command" && item.Request.GetProperty("ticketId").GetGuid() == ticket);
            Assert.Equal(AgentInputState.Cancelled, store.GetInputReceipt(AgentLocalStore.HumanCaller, queue.RequestId)!.State);
            Assert.Null(await owner.Storage.State.GetValueAsync(key, token));
        }
        finally
        {
            gate.Release.TrySetResult();
            target.BlockCommandStart = null;
            target.LoseCommandStartReply = false;
            await stops.StopAsync(session.SessionId);
            active.Complete(session.SessionId, run.Key.RunId, run.Key.RunRevision);
        }

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var (inline, inlineRun, inlineLoop) = Start("Caller-owned command", caller, callerOwned: true);
        try
        {
            var starts = target.Calls.Count(item => item.Method == "start-command");
            target.AfterReserve = () => store.SaveWorkspaceBinding(binding with { IsEnabled = false });
            try
            {
                var changed = await inlineLoop.InvokeToolAsync(new("rebound-before-start", "shell", JsonSerializer.Serialize(new
                    { command = BlockingCommand("must-not-launch") })), null, caller.Token);
                Assert.Equal(AgentToolSecurityErrorCodes.PermissionContextChanged, changed.Result!.ErrorCode);
                Assert.Equal(starts, target.Calls.Count(item => item.Method == "start-command"));
                Assert.False(File.Exists(Path.Combine(root, "must-not-launch")));
            }
            finally
            {
                target.AfterReserve = null;
                store.SaveWorkspaceBinding(binding);
            }
            var timeout = await inlineLoop.InvokeToolAsync(new("process-timeout", "shell", JsonSerializer.Serialize(new
                { command = BlockingCommand("timed-command"), foregroundWaitSeconds = 0, timeoutSeconds = 1 })), null, caller.Token);
            Assert.Equal(AgentToolResultErrorCodes.ShellTimeout, timeout.Result!.ErrorCode);
            var pending = inlineLoop.InvokeToolAsync(new("caller-deadline", "shell", JsonSerializer.Serialize(new
                { command = BlockingCommand("deadline-command"), foregroundWaitSeconds = 0, timeoutSeconds = 50 })), null, caller.Token).AsTask();
            await Until(() => File.Exists(Path.Combine(root, "deadline-command")), pending);
            var ticket = target.Calls.Last(item => item.Method == "start-command").Request.GetProperty("ticketId").GetGuid();
            caller.CancelAfter(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
            Assert.Contains(target.Calls, item => item.Method == "cancel-command" && item.Request.GetProperty("ticketId").GetGuid() == ticket);
        }
        finally
        {
            await stops.StopAsync(inline.SessionId);
            active.Complete(inline.SessionId, inlineRun.Key.RunId, inlineRun.Key.RunRevision);
        }

        using var submissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var packageRequest = (Caller: "example.automation", Id: Guid.NewGuid());
        var (submitted, submittedRun, submittedLoop) = Start("Run a command for the package", submissionCancellation,
            callerOwned: false, submission: packageRequest);
        try
        {
            var beforeReads = target.Calls.Count(item => item.Method == "read-command");
            var pending = submittedLoop.InvokeToolAsync(new("package-command", "shell", JsonSerializer.Serialize(new
                { command = BlockingCommand("package-command-launch"), foregroundWaitSeconds = 0, timeoutSeconds = 50 })),
                null, submissionCancellation.Token).AsTask();
            await Until(() => File.Exists(Path.Combine(root, "package-command-launch"))
                && target.Calls.Count(item => item.Method == "read-command") >= beforeReads + 2, pending);
            Assert.False(pending.IsCompleted);
            Assert.Equal(AgentSubmissionState.Running, store.GetPackageSubmissionStatus(packageRequest.Caller, packageRequest.Id)!.State);
            var ticket = target.Calls.Last(item => item.Method == "start-command").Request.GetProperty("ticketId").GetGuid();
            var cancelled = await stops.CancelPackageSubmissionAsync(packageRequest.Caller, packageRequest.Id, token);
            Assert.Equal(AgentSubmissionState.Cancelled, cancelled!.State);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
            Assert.Contains(target.Calls, item => item.Method == "cancel-command" && item.Request.GetProperty("ticketId").GetGuid() == ticket);
        }
        finally
        {
            await stops.StopAsync(submitted.SessionId);
            active.Complete(submitted.SessionId, submittedRun.Key.RunId, submittedRun.Key.RunRevision);
        }

        (AgentSessionRecord, AgentDurableRunRecord, AgentBehaviorLoopHost) Start(string message, CancellationTokenSource cancel,
            bool callerOwned, (string Caller, Guid Id)? submission = null)
        {
            var record = sessions.CreateSession(message, profileId: profile.ProfileId, workspaceId: workspace.WorkspaceId);
            AgentDurableRunRecord running;
            Guid userTurnId;
            if (submission is { } request)
            {
                store.SetSubmissionGrant(record.SessionId, workspace.WorkspaceId, profile.ProfileId, request.Caller, false);
                store.SubmitSessionInput(request.Caller, request.Id, record.SessionId, profile.ProfileId, workspace.WorkspaceId,
                    AgentInputMode.Queue, 0, message);
                var admitted = store.AdmitNextQueuedInput()!.Run;
                Assert.Equal(record.SessionId, admitted.Key.SessionId);
                running = store.TryBeginAdmittedRunExecution(admitted.Key, admitted.Epoch, "Running")!.Run;
                userTurnId = running.UserTurnId!.Value;
            }
            else
            {
                var reserved = sessions.ReserveRun(record.SessionId, profile.ProfileId, message);
                var started = store.TryStartRun(reserved.Key, reserved.Epoch, message, [], null, "Running")!;
                running = started.Transition.Run;
                userTurnId = started.UserTurn.TurnId;
            }
            active.Activate(record.SessionId, new(running.Key.RunId, running.Key.RunRevision, running.StartedAtUtc,
                profile.ProfileId, message, cancel) { DurableLease = new(running), IsCallerOwned = callerOwned });
            var host = services.GetRequiredService<AgentBehaviorLoopHostFactory>().Create(
                new(null, Descriptor: new("fixture", "Fixture", [], true, true)), record, profile, workspace, running.Key.RunId,
                running.Key.RunRevision, running.StartedAtUtc, message, userTurnId, binding);
            return (record, running, host);
        }

        Task<AgentInputReceipt> Input(AgentRunCommandKind kind, string message)
            => inputs.SubmitInputAsync(new(kind, session.SessionId, profile.ProfileId, message, workspace.WorkspaceId,
                UserTurnId: Guid.NewGuid(), ExpectedRunRevision: run.Key.RunRevision), token);

        async Task Until(Func<bool> condition, Task<AgentToolCallOutcome> pending)
        {
            while (!condition())
            {
                if (pending.IsCompleted) Assert.Fail("Shell returned before the expected boundary: " + JsonSerializer.Serialize(await pending));
                await Task.Delay(25, token);
            }
        }
    }
}
