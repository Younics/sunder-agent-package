using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class AgentNativeReleaseSmokeTests
{
    private const string LocalExecutionPackageId = "younics.ai.agent.execution.local";
    private const string DockerExecutionPackageId = "younics.ai.agent.execution.docker";
    private const string LmStudioPackageId = "younics.ai.agent.provider.lmstudio";
    private static readonly string[] LiveShellCompanionIds = [DockerExecutionPackageId, LocalExecutionPackageId, LmStudioPackageId];

    // A local replay uses the same scenario and installed Worker/App boundaries
    // as the Hub gate, without uploading the candidate files.
    [NativeReleaseFact]
    public async Task LiveShellArchives_InstallAndStopTheSameLoopbackProcess()
    {
        var rid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var archives = ReadArchives(RequiredMakerPath("SUNDER_AGENT_NATIVE_ARCHIVE_DIR", directory: true),
            rid, [AgentPackageId, ShellPackageId, .. LiveShellCompanionIds]);
        var root = Path.Combine(ResolvePhysicalDirectory(Path.GetTempPath()), "sunder-native-shell-" + Guid.NewGuid().ToString("N"));
        var paths = new RuntimePackagePaths(Path.Combine(root, "runtime"));
        RuntimeLocalState.EnsureInitialized(paths.RootPath);
        var host = CreateNativeRuntimeHost(paths, out var diagnostics, out var connection);
        var services = host.Services;
        var installed = services.GetRequiredService<InstalledPackageLifecycleService>();
        var sessions = services.GetRequiredService<PackageSessionLifecycleService>();
        var owner = services.GetRequiredService<RuntimeSessionOwner>();
        var observed = new HashSet<ExecutionRuntimeProcessObservation>();
        var temporary = new HashSet<string>(StringComparer.Ordinal);
        var initialized = false;
        await RunWithNativeCleanupAsync(async () =>
        {
            await StartNativeRuntimeHostAsync(host, connection);
            await installed.InitializeAsync();
            initialized = true;
            var runtime = await ProvisionWorkerRuntimeAsync(services);
            // Earlier LM Studio releases selected a different Agent inventory.
            // Current releases share the owner already supplied for installation.
            const string modelOwner = "SUNDER_AGENT_NATIVE_MODEL_OWNER_ARCHIVE";
            await PrepareNativeDevelopmentPackageAsync(services, archives[LmStudioPackageId], Path.Combine(root, "model-authority"),
                [Environment.GetEnvironmentVariable(modelOwner) is null
                    ? archives[AgentPackageId]
                    : RequiredMakerPath(modelOwner, directory: false)]);
            var result = await installed.ExecutePreparedMutationsAsync(archives.Select(pair =>
                new PackageStoreMutation(PackageStoreMutationKind.Install, pair.Key, pair.Value,
                    CapabilityConsent: ReadCapabilityConsent(pair.Value, rid))).ToArray(), CancellationToken.None);
            CaptureWorkers(owner, observed, temporary);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors.Concat(
                archives.Keys.Select(diagnostics.DescribeStandardError))));
            AssertSamePackageIds(archives.Keys, GetWorkers(owner).Keys);
            foreach (var loaded in owner.State.ActiveSession.LoadedPackageMap.Values)
            {
                Assert.Equal(PackageSourceKind.Installed, loaded.Source.Kind);
                CurrentRidRuntimeHostTestSupport.AssertRuntimeLaunch(loaded, runtime, services);
            }
            owner.MarkReady();
            var journey = await VerifyLiveShellAsync(services, rid, connection, root);
            Console.WriteLine(JsonSerializer.Serialize(new { archives = NativeArchiveInputs(archives), journey }));
        }, async () =>
        {
            try { if (initialized) await installed.ShutdownAsync(sessions); }
            finally
            {
                try { await host.StopAsync(CancellationToken.None); }
                finally { await DisposeRuntimeHostAsync(host, connection); }
                await AssertProcessesStoppedAsync(observed);
                Assert.All(temporary, path => Assert.False(Directory.Exists(path)));
                DeleteNativeFixtureRoot(root);
            }
        });
    }

    private static async Task<object> VerifyLiveShellAsync(IServiceProvider services, string rid, RuntimeConnectionInfo connection, string root)
    {
        var commandProviders = services.GetRequiredService<RuntimeRpcCatalog>().GetSnapshot().Providers
            .Where(provider => provider.ContractId == "younics.ai.agent.execution.commands").ToArray();
        Assert.All(commandProviders, provider => Assert.Equal(SunderRpcProviderState.Active, provider.State));
        var commandProviderPackageIds = commandProviders.Select(provider => provider.PackageId).Order(StringComparer.Ordinal).ToArray();
        AssertSamePackageIds([DockerExecutionPackageId, LocalExecutionPackageId], commandProviderPackageIds);

        const string fixtureContent = "native-live-shell-loopback";
        var workspace = Directory.CreateDirectory(Path.Combine(root, "live shell workspace")).FullName;
        Directory.CreateDirectory(Path.Combine(workspace, "spike"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "spike", "index.html"), fixtureContent);
        var launchLog = Path.Combine(workspace, "launches");
        await File.WriteAllTextAsync(Path.Combine(workspace, "serve.py"), """
            import functools
            import http.server
            import os
            import socketserver

            class LoopbackHTTPServer(http.server.ThreadingHTTPServer):
                def server_bind(self):
                    # Keep startup independent of reverse hostname lookup.
                    socketserver.TCPServer.server_bind(self)
                    self.server_name, self.server_port = self.server_address

            print("Loopback HTTP server initializing", flush=True)
            handler = functools.partial(http.server.SimpleHTTPRequestHandler, directory="spike")
            with LoopbackHTTPServer(("127.0.0.1", 0), handler) as server:
                with open("launches", "a", encoding="utf-8") as launches:
                    print(os.getpid(), server.server_address[1], file=launches)
                print("Loopback HTTP server ready", flush=True)
                server.serve_forever()
            """);
        var python = RequiredMakerPath("SUNDER_AGENT_NATIVE_PYTHON", directory: false).Replace("'", "'\\''");
        var command = $"exec '{python}' -B serve.py";
        if (OperatingSystem.IsWindows())
        {
            python = RequiredMakerPath("SUNDER_AGENT_NATIVE_PYTHON", directory: false).Replace("'", "''");
            command = $"& '{python}' -B serve.py";
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var arguments = JsonSerializer.Serialize(new { command, workingDirectory = workspace, timeoutSeconds = 3600, foregroundWaitSeconds = 1 });
        var model = WebApplication.CreateSlimBuilder();
        model.WebHost.UseUrls("http://127.0.0.1:0");
        await using var modelApp = model.Build();
        var receipt = new TaskCompletionSource<(string Content, TimeSpan Elapsed)>(TaskCreationOptions.RunContinuationsAsynchronously);
        long sentToolAt = 0;
        var dispatchCount = 0;
        const string toolCallId = "call_native_live_shell";
        modelApp.MapGet("/v1/models", () => Results.Json(new
        {
            @object = "list", data = new[] { new { id = "native-smoke", @object = "model", owned_by = "fixture" } },
        }));
        modelApp.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            try
            {
                using var request = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                var messages = request.RootElement.GetProperty("messages").EnumerateArray();
                var toolResult = messages.SingleOrDefault(message =>
                    message.TryGetProperty("tool_call_id", out var id) && id.GetString() == toolCallId);
                context.Response.ContentType = "text/event-stream";
                if (toolResult.ValueKind == JsonValueKind.Undefined)
                {
                    Assert.Equal(1, Interlocked.Increment(ref dispatchCount));
                    Assert.True(request.RootElement.TryGetProperty("tools", out var tools), "The fixture profile advertised no tools.");
                    var shell = Assert.Single(tools.EnumerateArray(), tool =>
                        tool.GetProperty("function").GetProperty("name").GetString() == "shell");
                    Assert.True(shell.GetProperty("function").GetProperty("parameters").GetProperty("properties")
                        .TryGetProperty("foregroundWaitSeconds", out _), "The bound Local target did not advertise Live Commands.");
                    Interlocked.Exchange(ref sentToolAt, Stopwatch.GetTimestamp());
                    await Frame(new
                    {
                        role = "assistant",
                        tool_calls = new[] { new { index = 0, id = toolCallId, type = "function", function = new { name = "shell", arguments } } },
                    });
                    await Frame(new { }, "tool_calls");
                }
                else
                {
                    receipt.TrySetResult((toolResult.GetProperty("content").GetRawText(),
                        Stopwatch.GetElapsedTime(Interlocked.Read(ref sentToolAt))));
                    await Frame(new { role = "assistant", content = "The loopback command returned." });
                    await Frame(new { }, "stop");
                }
                await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
            }
            catch (Exception error) { receipt.TrySetException(error); throw; }

            Task Frame(object delta, string? finish = null)
            {
                var body = JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-native-smoke", @object = "chat.completion.chunk", created = 0, model = "native-smoke",
                    choices = new[] { new { index = 0, delta, finish_reason = finish } },
                });
                return context.Response.WriteAsync($"data: {body}\n\n", context.RequestAborted);
            }
        });
        await modelApp.StartAsync(token);
        Assert.True(await services.GetRequiredService<PackageSettingsAccessService>().SetValueAsync(
            LmStudioPackageId, "connection.baseUrl", new Uri(new Uri(Assert.Single(modelApp.Urls)), "/v1").AbsoluteUri, token));
        await using var agent = await NativeAppRpcProxy.CreateAsync(services, AgentPackageId, rid, connection, Path.Combine(root, "shell-agent-app"));
        await using var panel = await NativeAppRpcProxy.CreateAsync(services, ShellPackageId, rid, connection, Path.Combine(root, "shell-panel-app"));
        // Shell release tests can use a pinned, published Agent whose closed
        // request schemas predate per-client response limits.
        var source = services.GetRequiredService<PackageSessionState>().GetActivePackageSources().Single(item => item.PackageId == AgentPackageId);
        var contracts = source.RpcContracts ?? await RuntimeRpcPackageMetadata.LoadContractsAsync(source, token);
        var ownerUse = Assert.Single(source.Manifest!.UsesContracts!, use =>
            use?.Role == SunderPackageFormat.AppHostRole && use.ContractId == AgentOwnerContractId)!;
        var definitions = contracts[PackageSessionPreparer.ContractKey(AgentOwnerContractId, ownerUse.ContractVersion!)].Definitions;
        var profile = await ProfileCommand(0, null);
        var profileId = profile.GetProperty("profile").GetProperty("profileId").GetString();
        await ProfileCommand(1, profileId);
        var created = await WorkspaceCommand(0, null, null, null);
        var workspaceId = created.GetProperty("workspace").GetProperty("workspaceId").GetString();
        var now = DateTimeOffset.UtcNow;
        await WorkspaceCommand(1, workspaceId, "local", new[]
        {
            new { pathId = "loopback-path", workspaceId, hostPath = workspace, isDefault = true, sortOrder = 0, createdAtUtc = now, updatedAtUtc = now },
        });
        var session = await Owner("session-command", new
        {
            kind = 0, session = (object?)null, title = "Live loopback", profileId, behaviorLoopId = (string?)null, workspaceId,
        }, token);
        var sessionId = session.GetProperty("session").GetProperty("session").GetProperty("sessionId").GetGuid();
        await Owner("permission-command", new
        {
            kind = 2, sessionId = (Guid?)null, isEnabled = (bool?)null, actionId = "shell.execute",
            boundaryId = "selected-execution-target", decision = "allow",
        }, token);
        var stopped = false;
        try
        {
            await RunCommand(0, "Start the loopback server.", token);
            var (modelReceipt, foregroundElapsed) = await receipt.Task.WaitAsync(token);
            var match = Regex.Match(modelReceipt, @"Command ([a-f0-9-]{36}) is running\.");
            Assert.True(match.Success, modelReceipt);
            Assert.InRange(foregroundElapsed.TotalSeconds, 0.9, 30);
            var commandId = Guid.Parse(match.Groups[1].Value);
            while (true)
            {
                var checkpoint = await Checkpoint(token);
                var status = checkpoint.GetProperty("status").GetString();
                if (status == "completed") break;
                Assert.Equal("running", status);
                await Task.Delay(100, token);
            }
            // Connect to the endpoint opened by this specific process, not a
            // pre-existing server. The append-only marker also detects replay.
            var startup = Stopwatch.StartNew();
            while (!File.Exists(launchLog) && startup.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(50, token);
            }
            if (!File.Exists(launchLog))
            {
                var detail = await Detail(commandId, token);
                Assert.True(File.Exists(launchLog), $"The detached loopback server did not start. {detail.GetRawText()}");
            }
            var launch = Assert.Single(await File.ReadAllLinesAsync(launchLog, token)).Split(' ');
            using var child = Process.GetProcessById(int.Parse(launch[0], System.Globalization.CultureInfo.InvariantCulture));
            var endpoint = new Uri($"http://127.0.0.1:{launch[1]}/");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
            Assert.Equal(fixtureContent, await http.GetStringAsync(endpoint, token));
            var running = await Detail(commandId, token);
            Assert.Equal(sessionId, running.GetProperty("item").GetProperty("sessionId").GetGuid());
            Assert.Equal("running", running.GetProperty("item").GetProperty("state").GetString());
            Assert.Contains("Loopback HTTP server ready", running.GetProperty("output").GetString()!);

            await RunCommand(2, null, token);
            stopped = true;
            await child.WaitForExitAsync(token);
            Assert.Equal("canceled", (await Detail(commandId, token)).GetProperty("item").GetProperty("state").GetString());
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync(endpoint, token));
            Assert.Equal(1, Volatile.Read(ref dispatchCount));
            Assert.Equal(string.Join(' ', launch), Assert.Single(await File.ReadAllLinesAsync(launchLog, token)));
            return new { commandId, sessionId, launches = 1, foregroundWaitSeconds = 1, elapsedMilliseconds = foregroundElapsed.TotalMilliseconds,
                turnCompleted = true, loopbackReached = true, finalState = "canceled", commandProviderPackageIds };
        }
        finally
        {
            if (!stopped) await RunCommand(2, null, CancellationToken.None);
        }

        Task<JsonElement> Owner(string method, object request, CancellationToken cancellation)
        {
            var schema = method switch
            {
                "run-command" => "AgentRunCommand",
                "chat-snapshot" => "AgentChatSnapshotRequest",
                _ => null,
            };
            var body = JsonSerializer.SerializeToNode(request)!.AsObject();
            if (schema is not null && definitions[schema].GetProperty("properties").TryGetProperty("responseValueBytes", out _))
                body.Add("responseValueBytes", null);
            return agent.InvokeAsync(AgentOwnerContractId, "agent-runtime", method, JsonSerializer.SerializeToElement(body), content: false, cancellation);
        }

        Task<JsonElement> ProfileCommand(int kind, string? profileId)
            => Owner("profile-command", new
            {
                kind, profileId, displayName = "Live Shell Smoke", description = (string?)null,
                instructions = (string?)null, chatProviderId = "lmstudio", chatModelId = "lmstudio/native-smoke",
                embeddingProviderId = (string?)null, embeddingModelId = (string?)null,
                assignments = new[] { new { kind = "tool", capabilityId = "shell", sourceId = "shell" } },
                behaviorLoopId = (string?)null, behaviorLoopSourceId = (string?)null, behaviorLoopSettingsJson = (string?)null,
                chatModelSettingsJson = (string?)null,
            }, token);

        Task<JsonElement> WorkspaceCommand(int kind, string? workspaceId, string? executionTargetId, object? paths)
            => Owner("workspace-command", new
            {
                kind, workspaceId, displayName = "Live Shell Smoke", description = (string?)null, paths,
                documents = (object?)null, executionTargetId, selectedProfileId = profileId,
            }, token);

        Task<JsonElement> RunCommand(int kind, string? userMessage, CancellationToken cancellation)
            => Owner("run-command", new
            {
                kind, sessionId, profileId, userMessage, workspaceId, attachmentHandles = (object?)null,
                rollbackAnchorTurnId = (Guid?)null, permissionRequestId = (string?)null, approveForSession = false,
                userTurnId = (Guid?)null, expectedRunRevision = (long?)null, questionId = (Guid?)null,
            }, cancellation);

        async Task<JsonElement> Checkpoint(CancellationToken cancellation)
        {
            var snapshot = await Owner("chat-snapshot", new
            {
                initialTranscriptLimit = 1, preferredProfileId = profileId, preferredWorkspaceId = workspaceId,
                preferredSessionId = sessionId, includeInitialTranscript = false, compactTranscript = false,
            }, cancellation);
            return snapshot.GetProperty("selectedSession").GetProperty("checkpoint");
        }

        Task<JsonElement> Detail(Guid commandId, CancellationToken cancellation)
            => panel.InvokeAsync("younics.ai.agent.tools.shell.commands", "commands", "detail",
                JsonSerializer.SerializeToElement(commandId), content: false, cancellation);
    }
}
