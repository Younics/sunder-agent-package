using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.TestSupport;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed partial class AgentSourceArtifactMigrationTests
{
    private static AgentToolExecutionContext ShellRunContext(AgentToolExecutionContext execution, string callId, string toolOwner)
        => execution with
        {
            ToolCallId = callId,
            ResourceOperation = new(execution.RunId!.Value, execution.RunRevision!.Value, callId, "shell.execute", -1,
                "workspace-generation", "binding-generation", toolOwner, "younics.ai.agent.execution.local", "live-test"),
        };

    // Keep the process alive until the test releases it, then return a known
    // nonzero status. On Windows use the selected cmd.exe and the script's
    // directory for both files, without starting a second shell.
    private static async Task<(string Command, string Launches, string Release)> PrepareGatedExitAsync(
        string root, string name, CancellationToken token)
    {
        var launches = name + "-launches";
        var release = name + "-release";
        string command;
        if (OperatingSystem.IsWindows())
        {
            var script = name + "-command.cmd";
            await File.WriteAllLinesAsync(Path.Combine(root, script),
                [
                    "@echo off",
                    $"echo launch>>\"%~dp0{launches}\"",
                    "echo pre-exit",
                    ":wait_for_release",
                    $"if not exist \"%~dp0{release}\" goto wait_for_release",
                    "echo finished untrusted-output",
                    "exit /b 23",
                ], token);
            command = @"call .\" + script;
        }
        else
        {
            command = $"echo launch >> {launches}; echo pre-exit; while [ ! -f {release} ]; do sleep 0.1; done; echo finished untrusted-output; exit 23";
        }
        return (command, Path.Combine(root, launches), Path.Combine(root, release));
    }

    private static async Task VerifyLiveShellCommand(string root, AgentToolExecutionContext execution,
        TestPackageContext shell, RegressionTestRpcState state, FilesTargetProbe target, FilesTargetProbe files,
        Func<string, object, AgentToolExecutionContext?, CancellationToken, Task<AgentToolResult>> execute)
    {
        const string contract = "younics.ai.agent.tools.shell.commands";
        var endpoint = Assert.Single(state.Discover(contract).Providers).Endpoint;
        var owner = new RegressionTestRpcClient(state, shell.PackageId);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        var (command, attempts, release) = await PrepareGatedExitAsync(root, "live", token);
        // Exercise the journal beyond the old 512-character cut-off on both
        // cmd.exe and POSIX shells without changing the launch or its output.
        command = command.Insert(command.IndexOf(' '), new string(' ', 540));
        var context = ShellRunContext(execution, "live-shell-call", shell.PackageId);
        var args = new { command, foregroundWaitSeconds = 0, timeoutSeconds = 30 };
        var gate = target.BlockCommandStart = new FilesCallGate();
        var dispatch = execute("shell", args, context, token);
        try
        {
            var first = await Task.WhenAny(gate.Started.Task, dispatch).WaitAsync(token);
            if (first == dispatch) Assert.Fail("The command returned before Start: " + (await dispatch).Content);
            var pending = Assert.Single((await Query(owner, "list", new { })).EnumerateArray());
            var id = pending.GetProperty("commandId").GetGuid();
            Assert.Equal("starting", pending.GetProperty("state").GetString());
            Assert.Equal(command[..480] + "…", pending.GetProperty("command").GetString());
            Assert.Equal(context.SessionId, pending.GetProperty("sessionId").GetGuid());
            Assert.False(File.Exists(attempts));
            var reservation = Assert.Single(target.Calls, item => item.Method == "reserve-command").Response;
            var saved = await shell.Storage.State.GetValueAsync("shell.command.v1." + id.ToString("N"), token);
            Assert.NotNull(saved);
            using var row = JsonDocument.Parse(saved);
            Assert.Equal(reservation.GetProperty("ticketId").GetGuid(), row.RootElement.GetProperty("TicketId").GetGuid());
            gate.Release.TrySetResult();
            var result = await dispatch.WaitAsync(token);
            Assert.False(result.IsError, result.Content);
            using var receipt = JsonDocument.Parse(result.StructuredPayloadJson!);
            Assert.Equal(id, receipt.RootElement.GetProperty("commandId").GetGuid());
            var detail = await ReadUntil(owner, id, "output before exit",
                item => item.GetProperty("output").GetString()!.Contains("pre-exit", StringComparison.Ordinal));
            Assert.Equal("running", detail.GetProperty("item").GetProperty("state").GetString());
            Assert.True(detail.GetProperty("canStop").GetBoolean());
            Assert.Equal(command, detail.GetProperty("item").GetProperty("command").GetString());
            Assert.DoesNotContain("finished", detail.GetProperty("output").GetString()!);
            // A new panel client and a retried tool call must join the original job.
            var reattached = new RegressionTestRpcClient(state, shell.PackageId);
            Assert.Equal(detail.GetProperty("output").GetString(), (await Query(reattached, "detail", id)).GetProperty("output").GetString());
            Assert.False((await execute("shell", args, context, token)).IsError);
            Assert.Equal("shell-command-conflict", (await execute("shell", new { command = "exit 0" }, context, token)).ErrorCode);
            var outsider = new RegressionTestRpcClient(state, "example.unrelated");
            await Assert.ThrowsAsync<SunderRpcException>(() => Query(outsider, "list", new { }));
            await Assert.ThrowsAsync<SunderRpcException>(() => Query(outsider, "detail", id));
            await Assert.ThrowsAsync<SunderRpcException>(() => Query(outsider, "stop", id));
            Assert.False((await Query(owner, "stop", Guid.NewGuid())).GetBoolean());
            // A replacement with the same package and provider must never get
            // the old ticket. Simulate a journal from another issuer epoch.
            var key = "shell.command.v1." + id.ToString("N");
            var original = (await shell.Storage.State.GetValueAsync(key, token))!;
            var stale = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(original)!;
            stale["TargetEpoch"] = JsonSerializer.SerializeToElement(stale["TargetEpoch"].GetInt64() + 1);
            var before = target.Calls.Count;
            try
            {
                await shell.Storage.State.SetValueAsync(key, JsonSerializer.Serialize(stale), token);
                Assert.False((await Query(owner, "stop", id)).GetBoolean());
                Assert.DoesNotContain(target.Calls.Skip(before), call => call.Method == "cancel-command");
            }
            finally { await shell.Storage.State.SetValueAsync(key, original, token); }
            // The tool already returned to Agent. An independent session using
            // this same workspace must still wait to write, but can read now.
            var otherSession = new AgentExecutionTargetContext(Guid.NewGuid(), execution.ProfileId, execution.Workspace!, execution.ExecutionBinding!);
            var client = execution.ExecutionTarget!.Service;
            var writtenPath = Path.Combine(root, "second-session-write");
            var writerDispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            files.BeforeWrite = _ => writerDispatched.TrySetResult();
            var writer = client.WriteFileAsync(otherSession, new(writtenPath, "written after exit"), token).AsTask();
            await writerDispatched.Task.WaitAsync(token);
            var reads = await Task.WhenAll(Enumerable.Range(0, 2)
                .Select(_ => client.ReadFileAsync(otherSession, new(attempts), token).AsTask()));
            Assert.All(reads, read => { Assert.False(read.IsError, read.Content); Assert.Contains("launch", read.Content); });
            Assert.False(writer.IsCompleted);
            Assert.False(File.Exists(writtenPath));
            await File.WriteAllTextAsync(release, "finish", token);
            var mutation = await writer.WaitAsync(token);
            Assert.False(mutation.IsError, mutation.Summary);
            Assert.Equal("written after exit", await File.ReadAllTextAsync(writtenPath, token));
            var final = await ReadUntil(reattached, id, "completion after release",
                item => item.GetProperty("item").GetProperty("state").GetString() == "completed");
            Assert.Equal(23, final.GetProperty("item").GetProperty("exitCode").GetInt32());
            Assert.False(final.GetProperty("canStop").GetBoolean());
            Assert.True((await Query(owner, "stop", id)).GetBoolean());
            Assert.Equal(23, (await Query(owner, "detail", id)).GetProperty("item").GetProperty("exitCode").GetInt32());
            Assert.Contains("finished", final.GetProperty("output").GetString());
            Assert.Equal("launch", Assert.Single(await File.ReadAllLinesAsync(attempts, token)).Trim());
            Assert.Single(target.Calls, item => item.Method == "start-command");

            var lostContext = ShellRunContext(execution, "lost-command-start-reply", shell.PackageId);
            var lostArgs = new { command = OperatingSystem.IsWindows() ? "echo once>>lost-launch" : "echo once >> lost-launch", foregroundWaitSeconds = 0 };
            target.LoseCommandStartReply = true;
            var uncertain = await Assert.ThrowsAsync<SunderRpcException>(() => execute("shell", lostArgs, lostContext, token));
            Assert.False(SunderRpcException.HasTrustedNoDispatchEvidence(uncertain));
            target.LoseCommandStartReply = false;
            var retry = await execute("shell", lostArgs, lostContext, token);
            Assert.False(retry.IsError, retry.Content);
            var lostId = (await Query(owner, "list", new { })).EnumerateArray().Single(item => item.GetProperty("commandId").GetGuid() != id)
                .GetProperty("commandId").GetGuid();
            var recovered = await ReadUntil(owner, lostId, "completion after reconnecting",
                item => item.GetProperty("item").GetProperty("state").GetString() == "completed");
            Assert.Equal(0, recovered.GetProperty("item").GetProperty("exitCode").GetInt32());
            Assert.Equal("once", Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "lost-launch"), token)).Trim());
            Assert.Equal(2, target.Calls.Count(item => item.Method == "start-command"));

            // A damaged record must still block replay of its call, retain the
            // long command file and leave the other commands usable.
            var completed = (await shell.Storage.State.GetValueAsync(key, token))!;
            var reservations = target.Calls.Count(item => item.Method == "reserve-command");
            await shell.Storage.State.SetValueAsync(key, "{", token);
            Assert.Equal(lostId, Assert.Single((await Query(owner, "list", new { })).EnumerateArray()).GetProperty("commandId").GetGuid());
            Assert.Equal(AgentToolResultErrorCodes.ToolOutcomeAmbiguous, (await execute("shell", args, context, token)).ErrorCode);
            Assert.Equal(reservations, target.Calls.Count(item => item.Method == "reserve-command"));
            var withoutEpoch = stale.Where(pair => pair.Key != "TargetEpoch").ToDictionary(pair => pair.Key, pair => pair.Value);
            await shell.Storage.State.SetValueAsync(key, JsonSerializer.Serialize(withoutEpoch), token);
            Assert.Equal(lostId, Assert.Single((await Query(owner, "list", new { })).EnumerateArray()).GetProperty("commandId").GetGuid());
            stale["TargetActivation"] = JsonSerializer.SerializeToElement(Guid.Empty);
            var damaged = JsonSerializer.Serialize(stale);
            await shell.Storage.State.SetValueAsync(key, damaged, token);
            Assert.Equal(lostId, Assert.Single((await Query(owner, "list", new { })).EnumerateArray()).GetProperty("commandId").GetGuid());
            // The 32 pending slots include damaged records. Reject a new
            // launch before even reserving a ticket; leave room after repair.
            var unreadable = Enumerable.Range(0, 31).Select(_ => $"shell.command.v1.{Guid.NewGuid():N}").ToArray();
            foreach (var invalidKey in unreadable) await shell.Storage.State.SetValueAsync(invalidKey, "{", token);
            var blocked = await execute("shell", new { command = "echo blocked" },
                ShellRunContext(execution, "blocked", shell.PackageId), token);
            Assert.Equal("shell-command-limit", blocked.ErrorCode);
            Assert.Equal(reservations, target.Calls.Count(item => item.Method == "reserve-command"));
            foreach (var invalidKey in unreadable) await shell.Storage.State.DeleteValueAsync(invalidKey, token);
            var cancel = await PrepareGatedExitAsync(root, "stop", token);
            var cancelResult = await execute("shell", new { command = cancel.Command, foregroundWaitSeconds = 0 },
                ShellRunContext(execution, "panel-stop", shell.PackageId), token);
            using var stopReceipt = JsonDocument.Parse(cancelResult.StructuredPayloadJson!);
            var running = stopReceipt.RootElement.GetProperty("commandId").GetGuid();
            await ReadUntil(owner, running, "start", item => item.GetProperty("output").GetString()!.Contains("pre-exit"));
            var waitingResult = await execute("shell", new { command = "echo waiting", foregroundWaitSeconds = 0 },
                ShellRunContext(execution, "panel-stop-queued", shell.PackageId), token);
            using var queued = JsonDocument.Parse(waitingResult.StructuredPayloadJson!);
            var waiting = queued.RootElement.GetProperty("commandId").GetGuid();
            Assert.True((await Query(owner, "stop", waiting)).GetBoolean());
            Assert.Equal("canceled", (await Query(owner, "detail", waiting)).GetProperty("item").GetProperty("state").GetString());
            Assert.Equal("running", (await Query(owner, "detail", running)).GetProperty("item").GetProperty("state").GetString());
            Assert.True((await Query(owner, "stop", running)).GetBoolean());
            Assert.Equal("canceled", (await Query(owner, "detail", running)).GetProperty("item").GetProperty("state").GetString());
            Assert.Equal(damaged, await shell.Storage.State.GetValueAsync(key, token));
            await shell.Storage.State.SetValueAsync(key, completed, token);
            Assert.Equal(command, (await Query(owner, "detail", id)).GetProperty("item").GetProperty("command").GetString());
            Assert.Single(await File.ReadAllLinesAsync(attempts, token));
        }
        finally
        {
            gate.Release.TrySetResult();
            target.BlockCommandStart = null;
            target.LoseCommandStartReply = false;
            files.BeforeWrite = null;
            await File.WriteAllTextAsync(release, "finish");
        }

        Task<JsonElement> Query(RegressionTestRpcClient caller, string method, object data)
            => caller.InvokeAsync(endpoint, "commands", method, JsonSerializer.SerializeToElement(data), cancellationToken: token).AsTask();

        async Task<JsonElement> ReadUntil(RegressionTestRpcClient caller, Guid id, string expected, Func<JsonElement, bool> ready)
        {
            JsonElement last = default;
            try
            {
                while (true)
                {
                    last = await Query(caller, "detail", id);
                    if (ready(last)) return last;
                    var state = last.GetProperty("item").GetProperty("state").GetString();
                    if (state is "completed" or "failed" or "canceled" or "timed-out")
                        Assert.Fail($"Command reached {state} while waiting for {expected}: {last}");
                    await Task.Delay(50, token);
                }
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for {expected}. Last command detail: {last}", error);
            }
        }
    }
}
