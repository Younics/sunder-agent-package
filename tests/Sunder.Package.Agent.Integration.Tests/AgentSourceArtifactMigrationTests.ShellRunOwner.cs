using System.Net;
using System.Net.Sockets;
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
        var store = services.GetRequiredService<AgentLocalStore>();
        store.SaveWorkspaceAggregate(workspace, workspace.Paths!, [], binding);
        workspace = store.GetWorkspace(workspace.WorkspaceId)!;
        var profile = Assert.Single(store.ListProfiles()) with { SelectableCapabilityAssignments = [new("tool", "shell", "shell")] };
        store.SaveProfile(profile);
        services.GetRequiredService<AgentPermissionService>().SaveOverride("shell.execute", "selected-execution-target", AgentPermissionDecision.Allow);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var scenario = new ShellRunScenario(services, root, workspace, binding, profile, target, budget.Token);
        await scenario.VerifySteeringAndStopAsync(owner, state);
        await scenario.VerifyConcurrentStopAsync();
        await scenario.VerifyDetachedCompletionAsync();
        await scenario.VerifyCallerCancellationAsync();
        await scenario.VerifyPackageCancellationAsync();
    }

    private sealed class ShellRunScenario(IServiceProvider services, string root, AgentWorkspaceRecord workspace,
        AgentWorkspaceBindingRecord binding, AgentProfileRecord profile, FilesTargetProbe target, CancellationToken token)
    {
        private readonly AgentSessionService _sessions = services.GetRequiredService<AgentSessionService>();
        private readonly AgentActiveRunRegistry _active = services.GetRequiredService<AgentActiveRunRegistry>();
        private readonly AgentRunStopCoordinator _stops = services.GetRequiredService<AgentRunStopCoordinator>();
        private readonly AgentLocalStore _store = services.GetRequiredService<AgentLocalStore>();

        private static string BlockingCommand(string marker) => OperatingSystem.IsWindows()
            ? $"echo launch>>{marker} & powershell.exe -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 60\""
            : $"echo launch >> {marker}; exec sleep 60";

        private int Starts => target.Calls.Count(item => item.Method == "start-command");
        private Guid LastReservation => target.Calls.Last(item => item.Method == "reserve-command").Response.GetProperty("ticketId").GetGuid();
        private Guid LastStart => target.Calls.Last(item => item.Method == "start-command").Request.GetProperty("ticketId").GetGuid();
        private void AssertCancelled(Guid ticket)
            => Assert.Contains(target.Calls, item => item.Method == "cancel-command" && item.Request.GetProperty("ticketId").GetGuid() == ticket);

        internal async Task VerifySteeringAndStopAsync(TestPackageContext owner, RegressionTestRpcState state)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var (run, loop) = Start("Steer a shell command", cancel, callerOwned: false);
            var prefix = $"run.shell-command.v1.{run.SessionId:N}.";
            var damaged = prefix + Guid.Empty.ToString("N");
            var initialStarts = Starts;
            var gate = target.BlockCommandStart = new FilesCallGate();
            target.LoseCommandStartReply = true;
            try
            {
                // Force the running writer to sort first in the owner journal. Canceling
                // in key order would let the queued commands write during recovery.
                var calls = new[] { "shell-a", "shell-b", "shell-c" }.OrderBy(id =>
                    AgentShellCommandReservation.IdFor(run.SessionId, run.RunId, run.RunRevision, id).ToString("N"),
                    StringComparer.Ordinal).ToArray();
                var (commandId, ticket, queue) = await SteerAfterLostReplyAsync(owner, prefix, run, loop, calls[0], gate, cancel.Token);
                Assert.Equal(initialStarts + 1, Starts);
                Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "owned-live-launch"), token));

                // Both Starts wait behind the same writer. Only the second reply arrives.
                target.BlockCommandStart = null;
                var uncertain = await InvokeDetached(loop, calls[1], "echo uncertain >> unexpected-launch", 30);
                Assert.Equal("unconfirmed", uncertain.State);
                var uncertainTicket = LastReservation;
                target.LoseCommandStartReply = false;
                var queued = await InvokeDetached(loop, calls[2], "echo queued >> unexpected-launch", 30);
                Assert.Equal("queued", queued.State);
                var queuedTicket = LastReservation;
                Assert.Equal(initialStarts + 3, Starts);
                Assert.Equal(AgentRunStatus.Completed, loop.SaveCheckpoint(AgentRunStatus.Completed, "Finished the turn").Status);
                _active.Complete(run.SessionId, run.RunId, run.RunRevision);

                await VerifyStopAcrossCatalogGapAsync(owner, state, run.SessionId, prefix, commandId);
                var key = prefix + commandId.ToString("N");
                var saved = JsonSerializer.Deserialize<AgentRunShellCommands.Ownership>((await owner.Storage.State.GetValueAsync(key, token))!)!;
                target.UnretainedCommand = uncertainTicket;
                var reopened = CreateGeneratedWorker(typeof(AgentSessionService).Assembly, owner, new RegressionTestRpcClient(state, owner.PackageId));
                await using var lifetime = reopened.Lifetime;
                // Recovery must honor the saved Stop without a second user request.
                var before = target.Calls.Count;
                await owner.Storage.State.SetValueAsync(damaged, "{", token);
                var commands = reopened.Services.GetRequiredService<AgentRunShellCommands>();
                Assert.True(await commands.ReconcileAsync(token));
                var stopsSent = target.Calls.Skip(before).Where(call => call.Method == "cancel-command")
                    .Select(call => call.Request.GetProperty("ticketId").GetGuid()).ToArray();
                Assert.Equal(3, stopsSent.Length);
                Assert.Equal(ticket, stopsSent[^1]);
                Assert.Contains(uncertainTicket, stopsSent);
                Assert.Contains(queuedTicket, stopsSent);
                Assert.False(File.Exists(Path.Combine(root, "unexpected-launch")));
                Assert.Equal(AgentInputState.Cancelled, _store.GetInputReceipt(AgentLocalStore.HumanCaller, queue.RequestId)!.State);
                Assert.Equal("Shell command canceled", CommandDetail(run.SessionId, commandId).ResultSummary);
                Assert.Equal("Final status unavailable", CommandDetail(run.SessionId, uncertain.Id).ResultSummary);
                Assert.Equal("Shell command canceled", CommandDetail(run.SessionId, queued.Id).ResultSummary);
                await VerifyUnavailableCommandAsync(state, uncertain.Id, uncertainTicket);
                // Retain the damaged entry for diagnosis without waking every
                // five seconds once the three real tickets have been settled.
                Assert.False(await commands.ReconcileAsync(token));
                Assert.Equal("{", await owner.Storage.State.GetValueAsync(damaged, token));
                await owner.Storage.State.DeleteValueAsync(damaged, token);
                // A structurally readable record with an impossible or missing
                // issuer is damage, distinct from an absent but valid issuer.
                var settled = target.Calls.Count;
                foreach (var invalid in new[]
                {
                    saved.Command with { ActivationId = Guid.Empty },
                    saved.Command with { ActivationEpoch = -1 },
                    saved.Command with { SessionGeneration = long.MaxValue },
                })
                {
                    var json = JsonSerializer.Serialize(saved with { Command = invalid });
                    await owner.Storage.State.SetValueAsync(key, json, token);
                    Assert.False(await commands.ReconcileAsync(token));
                    Assert.Equal(json, await owner.Storage.State.GetValueAsync(key, token));
                }
                var incomplete = JsonSerializer.Serialize(new { saved.Command, saved.ToolId });
                await owner.Storage.State.SetValueAsync(key, incomplete, token);
                Assert.False(await commands.ReconcileAsync(token));
                Assert.Equal(incomplete, await owner.Storage.State.GetValueAsync(key, token));
                Assert.Equal(settled, target.Calls.Count);
                await owner.Storage.State.DeleteValueAsync(key, token);
                Assert.Empty(await owner.Storage.State.ListKeysAsync(prefix, token));
                var stops = reopened.Services.GetRequiredService<AgentRunStopCoordinator>();
                Assert.Equal(AgentRunStatus.Completed, (await stops.StopAsync(run.SessionId))!.Status);
                Assert.DoesNotContain(_store.ListTurns(run.SessionId), AgentToolNotice.IsNotice);
                Assert.Equal(initialStarts + 3, Starts);
            }
            finally
            {
                gate.Release.TrySetResult();
                target.BlockCommandStart = null;
                target.LoseCommandStartReply = false;
                target.UnretainedCommand = null;
                await owner.Storage.State.DeleteValueAsync(damaged, CancellationToken.None);
                await StopAsync(run);
            }
        }

        private async Task VerifyUnavailableCommandAsync(RegressionTestRpcState state, Guid command, Guid ticket)
        {
            var panel = new RegressionTestRpcClient(state, AgentShellCommandReservation.ShellPackage);
            var endpoint = Assert.Single(state.Discover("younics.ai.agent.tools.shell.commands").Providers).Endpoint;
            async Task<string?> ReadStateAsync()
            {
                var detail = await panel.InvokeAsync(endpoint, "commands", "detail",
                    JsonSerializer.SerializeToElement(command), cancellationToken: token);
                return detail.GetProperty("item").GetProperty("state").GetString();
            }

            Assert.Equal("unavailable", await ReadStateAsync());
            // Refresh must use the terminal journal row, even after the probe is removed.
            target.UnretainedCommand = null;
            var before = target.Calls.Count;
            Assert.Equal("unavailable", await ReadStateAsync());
            Assert.DoesNotContain(target.Calls.Skip(before), call => call.Method == "read-command"
                && call.Request.GetProperty("ticket").GetProperty("ticketId").GetGuid() == ticket);
        }

        private async Task<(Guid CommandId, Guid Ticket, AgentInputReceipt Queue)> SteerAfterLostReplyAsync(
            TestPackageContext owner, string prefix, AgentDurableRunKey run,
            AgentBehaviorLoopHost loop, string callId, FilesCallGate gate, CancellationToken runToken)
        {
            var inputs = services.GetRequiredService<AgentUserMessageRunCoordinator>();
            var call = new AgentToolCallRequest(callId, "shell", JsonSerializer.Serialize(new
                { command = BlockingCommand("owned-live-launch"), foregroundWaitSeconds = 60, timeoutSeconds = 50 }));
            var work = loop.InvokeToolAsync(call, null, runToken).AsTask();
            if (await Task.WhenAny(gate.Started.Task, work).WaitAsync(token) == work)
                Assert.Fail("Shell returned before Agent dispatched Start: " + JsonSerializer.Serialize(await work));
            var key = Assert.Single(await owner.Storage.State.ListKeysAsync(prefix, token));
            var ticket = LastReservation;
            Assert.Contains(ticket.ToString(), await owner.Storage.State.GetValueAsync(key, token), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(root, "owned-live-launch")));
            gate.Release.TrySetResult();
            await Until(() => File.Exists(Path.Combine(root, "owned-live-launch")), work);
            var queue = await Input(AgentRunCommandKind.Queue, "For the next turn");
            var reads = target.Calls.Count(item => item.Method == "read-command");
            await Until(() => target.Calls.Count(item => item.Method == "read-command") >= reads + 2, work);
            Assert.False(work.IsCompleted);
            Assert.Null(_store.GetTurn(queue.RequestId));
            var steer = await Input(AgentRunCommandKind.Steer, "Inspect the running command");
            var outcome = await work.WaitAsync(token);
            Assert.Equal(AgentToolCallOutcomeKind.Executed, outcome.Kind);
            Assert.False(outcome.Result!.IsError, outcome.Result.Content);
            Assert.NotNull(outcome.Result.StructuredPayloadJson);
            using var receipt = JsonDocument.Parse(outcome.Result.StructuredPayloadJson);
            var commandId = receipt.RootElement.GetProperty("commandId").GetGuid();
            Assert.Equal("running", receipt.RootElement.GetProperty("state").GetString());
            Assert.Equal(key, prefix + commandId.ToString("N"));
            Assert.Null(_store.GetTurn(steer.RequestId));
            Assert.True(loop.DeliverSteers(completing: false));
            Assert.Equal(AgentInputState.Delivered, _store.GetInputReceipt(AgentLocalStore.HumanCaller, steer.RequestId)!.State);
            Assert.Equal(ticket, LastStart);
            Assert.DoesNotContain(ticket.ToString(), JsonSerializer.Serialize(_sessions.ListTurns(run.SessionId)), StringComparison.OrdinalIgnoreCase);
            return (commandId, ticket, queue);

            Task<AgentInputReceipt> Input(AgentRunCommandKind kind, string message)
                => inputs.SubmitInputAsync(new(kind, run.SessionId, profile.ProfileId, message, workspace.WorkspaceId,
                    UserTurnId: Guid.NewGuid(), ExpectedRunRevision: run.RunRevision), token);
        }

        internal async Task VerifyConcurrentStopAsync()
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var (run, host) = Start("Stop during a foreground command", cancel, callerOwned: false);
            var gate = new FilesCallGate();
            try
            {
                var pending = host.InvokeToolAsync(new("foreground", "shell", JsonSerializer.Serialize(new
                    { command = BlockingCommand("foreground-launch"), foregroundWaitSeconds = 45, timeoutSeconds = 50 })),
                    null, cancel.Token).AsTask();
                await Until(() => File.Exists(Path.Combine(root, "foreground-launch")), pending);
                var ticket = LastReservation;
                target.BlockNextCancel = gate;
                var stop = _stops.StopAsync(run.SessionId);
                await gate.Started.Task.WaitAsync(token);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
                // A recovery pass can see a partial batch while the explicit Stop
                // is still working its way through the sessions in the tree.
                var owner = services.GetRequiredService<AgentRunShellCommands>();
                Assert.True(await owner.ReconcileAsync(token));
                Assert.DoesNotContain(target.Calls, WasCancelled);
                gate.Release.TrySetResult();
                Assert.Equal(AgentRunStatus.Stopped, (await stop.WaitAsync(token))!.Status);
                Assert.Single(target.Calls, WasCancelled);
                Assert.False(await owner.ReconcileAsync(token));

                bool WasCancelled((string Method, JsonElement Request, JsonElement Response) call) =>
                    call.Method == "cancel-command" && call.Request.GetProperty("ticketId").GetGuid() == ticket;
            }
            finally
            {
                target.BlockNextCancel = null;
                gate.Release.TrySetResult();
                await StopAsync(run);
            }
        }

        internal async Task VerifyCallerCancellationAsync()
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var (run, loop) = Start("Caller-owned command", caller, callerOwned: true);
            try
            {
                var starts = Starts;
                target.AfterReserve = () => _store.SaveWorkspaceBinding(binding with { IsEnabled = false });
                try
                {
                    var changed = await loop.InvokeToolAsync(new("rebound-before-start", "shell", JsonSerializer.Serialize(new
                        { command = BlockingCommand("must-not-launch") })), null, caller.Token);
                    Assert.Equal(AgentToolSecurityErrorCodes.PermissionContextChanged, changed.Result!.ErrorCode);
                    Assert.Equal(starts, Starts);
                    Assert.False(File.Exists(Path.Combine(root, "must-not-launch")));
                }
                finally
                {
                    target.AfterReserve = null;
                    _store.SaveWorkspaceBinding(binding);
                }
                var timeout = await loop.InvokeToolAsync(new("process-timeout", "shell", JsonSerializer.Serialize(new
                    { command = BlockingCommand("timed-command"), foregroundWaitSeconds = 0, timeoutSeconds = 1 })), null, caller.Token);
                Assert.Equal(AgentToolResultErrorCodes.ShellTimeout, timeout.Result!.ErrorCode);
                var pending = loop.InvokeToolAsync(new("caller-deadline", "shell", JsonSerializer.Serialize(new
                    { command = BlockingCommand("deadline-command"), foregroundWaitSeconds = 0, timeoutSeconds = 50 })), null, caller.Token).AsTask();
                await Until(() => File.Exists(Path.Combine(root, "deadline-command")), pending);
                var ticket = LastStart;
                caller.CancelAfter(TimeSpan.FromMilliseconds(50));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
                AssertCancelled(ticket);
            }
            finally { await StopAsync(run); }
        }

        internal async Task VerifyPackageCancellationAsync()
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var request = (Caller: "example.automation", Id: Guid.NewGuid());
            var (run, loop) = Start("Run a command for the package", cancel, callerOwned: false, submission: request);
            try
            {
                var beforeReads = target.Calls.Count(item => item.Method == "read-command");
                var pending = loop.InvokeToolAsync(new("package-command", "shell", JsonSerializer.Serialize(new
                    { command = BlockingCommand("package-command-launch"), foregroundWaitSeconds = 0, timeoutSeconds = 50 })),
                    null, cancel.Token).AsTask();
                await Until(() => File.Exists(Path.Combine(root, "package-command-launch"))
                    && target.Calls.Count(item => item.Method == "read-command") >= beforeReads + 2, pending);
                Assert.False(pending.IsCompleted);
                Assert.Equal(AgentSubmissionState.Running, _store.GetPackageSubmissionStatus(request.Caller, request.Id)!.State);
                var ticket = LastStart;
                var cancelled = await _stops.CancelPackageSubmissionAsync(request.Caller, request.Id, token);
                Assert.Equal(AgentSubmissionState.Cancelled, cancelled!.State);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
                AssertCancelled(ticket);
            }
            finally { await StopAsync(run); }
        }

        private async Task VerifyStopAcrossCatalogGapAsync(TestPackageContext owner, RegressionTestRpcState state,
            Guid sessionId, string prefix, Guid id)
        {
            // Reopen with an empty catalog, then expose a provider with the
            // same name but a different activation. Neither can settle a ticket.
            using var gap = new RegressionTestRpcState(workerStyleProviderBoundary: true);
            var worker = CreateGeneratedWorker(typeof(AgentSessionService).Assembly, owner, new RegressionTestRpcClient(gap, owner.PackageId));
            await using var workerLifetime = worker.Lifetime;
            var stops = worker.Services.GetRequiredService<AgentRunStopCoordinator>();
            // An unreadable row sorts before the three valid tickets. Their
            // durable stop must still survive the catalog gap and a restart.
            var damaged = prefix + Guid.Empty.ToString("N");
            await owner.Storage.State.SetValueAsync(damaged, "{", token);
            await Assert.ThrowsAnyAsync<JsonException>(() => stops.StopAsync(sessionId));
            await owner.Storage.State.DeleteValueAsync(damaged, token);
            var keys = await owner.Storage.State.ListKeysAsync(prefix, token);
            Assert.Equal(3, keys.Count);
            foreach (var key in keys)
            {
                var json = await owner.Storage.State.GetValueAsync(key, token);
                Assert.True(JsonSerializer.Deserialize<AgentRunShellCommands.Ownership>(json!)!.IsStopping);
            }
            Assert.Equal(AgentRunStatus.Completed, _sessions.GetLatestCheckpoint(sessionId)!.Status);
            var issuer = Assert.Single(state.Discover("younics.ai.agent.execution.commands").Providers);
            var replacement = new FilesTargetProbe(target);
            gap.Add(issuer.PackageId, CurrentPublicRpcDescriptors.Get(issuer.ContractId), replacement, replacement,
                Noop.Instance, issuer.ProviderId, issuer.PackageVersion, Guid.NewGuid());
            Assert.True(await worker.Services.GetRequiredService<AgentRunShellCommands>().ReconcileAsync(token));
            Assert.Empty(replacement.Calls);
            Assert.Null(_store.GetTurn(id));
            Assert.Equal(3, (await owner.Storage.State.ListKeysAsync(prefix, token)).Count);
        }

        private AgentTranscriptToolDetailRecord CommandDetail(Guid sessionId, Guid commandId)
        {
            var receipt = Assert.Single(_store.ListTurns(sessionId).SelectMany(turn => turn.Items),
                item => item.Kind == AgentTurnItemKind.ToolResult && item.StructuredPayloadJson?.Contains(commandId.ToString()) == true);
            return _store.GetTranscriptToolDetail(new(sessionId, receipt.ToolExecutionId))!;
        }

        internal async Task VerifyDetachedCompletionAsync()
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var (run, host) = Start("Observe completed commands", cancel, callerOwned: false);
            var commands = services.GetRequiredService<AgentRunShellCommands>();
            try
            {
                var site = Directory.CreateDirectory(Path.Combine(root, "public")).FullName;
                await File.WriteAllTextAsync(Path.Combine(site, "index.html"), "Live site", token);
                var probe = await PrepareGatedExitAsync(root, "detached", token);
                var exit = await InvokeDetached(host, "detached-exit", probe.Command, 20);
                var ticket = LastReservation;
                using var reservation = new TcpListener(IPAddress.Loopback, 0);
                reservation.Start();
                var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
                reservation.Stop();
                // Start the preview after dispatching the exit probe so slow process
                // startup cannot consume the preview's lifetime before the HTTP check.
                var server = await InvokeDetached(host, "static-site", $"sunder:serve {port}", 10, "public", 1);
                Assert.Equal("running", server.State);
                host.SaveCheckpoint(AgentRunStatus.Completed, "Finished the turn");
                _active.Complete(run.SessionId, run.RunId, run.RunRevision);
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
                Assert.Equal("Live site", await client.GetStringAsync($"http://127.0.0.1:{port}/", token));
                await File.WriteAllTextAsync(probe.Release, "finish", token);
                while (CommandDetail(run.SessionId, exit.Id).Status != AgentToolExecutionStatus.Failed
                    || CommandDetail(run.SessionId, server.Id).Status != AgentToolExecutionStatus.Failed)
                {
                    await commands.ReconcileAsync(token);
                    await Task.Delay(200, token);
                }
                Assert.Contains("timed out", CommandDetail(run.SessionId, server.Id).ResultSummary);
                Assert.Equal("launch", Assert.Single(await File.ReadAllLinesAsync(probe.Launches, token)).Trim());
                var page = target.Calls.Last(call => call.Method == "read-command"
                    && call.Request.GetProperty("ticket").GetProperty("ticketId").GetGuid() == ticket).Response;
                Assert.Equal("completed", page.GetProperty("state").GetString());
                var result = page.GetProperty("result");
                Assert.False(result.GetProperty("timedOut").GetBoolean(), result.ToString());
                Assert.Equal(23, result.GetProperty("exitCode").GetInt32());
                Assert.Contains("untrusted-output", result.GetProperty("output").GetString());
                var detail = CommandDetail(run.SessionId, exit.Id);
                Assert.Contains("exited with code 23", detail.ResultSummary);
                Assert.Contains("untrusted-output", detail.OutputText);
                Assert.DoesNotContain("untrusted-output", _store.GetToolExecutionResult(detail.ToolExecutionId!.Value)!.Content);
                Assert.False(await commands.ReconcileAsync(token));
                Assert.DoesNotContain(_store.ListTurns(run.SessionId), AgentToolNotice.IsNotice);
            }
            finally { await StopAsync(run); }
        }

        private async Task<(Guid Id, string State)> InvokeDetached(AgentBehaviorLoopHost host, string id, string command,
            int timeoutSeconds, string? workingDirectory = null, int foregroundWaitSeconds = 0)
        {
            var arguments = workingDirectory is null
                ? JsonSerializer.Serialize(new { command, timeoutSeconds, foregroundWaitSeconds })
                : JsonSerializer.Serialize(new { command, workingDirectory, timeoutSeconds, foregroundWaitSeconds });
            var call = new AgentToolCallRequest(id, "shell", arguments);
            var outcome = await host.InvokeToolAsync(call, null, token);
            var result = Assert.IsType<AgentToolResult>(outcome.Result);
            Assert.True(result.StructuredPayloadJson is not null, result.Content);
            using var payload = JsonDocument.Parse(result.StructuredPayloadJson);
            return (payload.RootElement.GetProperty("commandId").GetGuid(), payload.RootElement.GetProperty("state").GetString()!);
        }

        private (AgentDurableRunKey, AgentBehaviorLoopHost) Start(string message, CancellationTokenSource cancel,
            bool callerOwned, (string Caller, Guid Id)? submission = null)
        {
            var record = _sessions.CreateSession(message, profileId: profile.ProfileId, workspaceId: workspace.WorkspaceId);
            AgentDurableRunRecord running;
            Guid userTurnId;
            if (submission is { } request)
            {
                _store.SetSubmissionGrant(record.SessionId, workspace.WorkspaceId, profile.ProfileId, request.Caller, false);
                _store.SubmitSessionInput(request.Caller, request.Id, record.SessionId, profile.ProfileId, workspace.WorkspaceId,
                    AgentInputMode.Queue, 0, message);
                var admitted = _store.AdmitNextQueuedInput()!.Run;
                Assert.Equal(record.SessionId, admitted.Key.SessionId);
                running = _store.TryBeginAdmittedRunExecution(admitted.Key, admitted.Epoch, "Running")!.Run;
                userTurnId = running.UserTurnId!.Value;
            }
            else
            {
                var reserved = _sessions.ReserveRun(record.SessionId, profile.ProfileId, message);
                var started = _store.TryStartRun(reserved.Key, reserved.Epoch, message, [], null, "Running")!;
                running = started.Transition.Run;
                userTurnId = started.UserTurn.TurnId;
            }
            _active.Activate(record.SessionId, new(running.Key.RunId, running.Key.RunRevision, running.StartedAtUtc,
                profile.ProfileId, message, cancel) { DurableLease = new(running), IsCallerOwned = callerOwned });
            var host = services.GetRequiredService<AgentBehaviorLoopHostFactory>().Create(
                new(null, Descriptor: new("fixture", "Fixture", [], true, true)), record, profile, workspace, running.Key.RunId,
                running.Key.RunRevision, running.StartedAtUtc, message, userTurnId, binding);
            return (running.Key, host);
        }

        private async Task StopAsync(AgentDurableRunKey key)
        {
            await _stops.StopAsync(key.SessionId);
            _active.Complete(key.SessionId, key.RunId, key.RunRevision);
        }

        private async Task Until(Func<bool> condition, Task<AgentToolCallOutcome> pending)
        {
            while (!condition())
            {
                if (pending.IsCompleted) Assert.Fail("Shell returned before the expected boundary: " + JsonSerializer.Serialize(await pending));
                await Task.Delay(25, token);
            }
        }
    }
}
