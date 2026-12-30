extern alias AgentApp;

using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.TestSupport;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Worker;
using Xunit;

namespace Sunder.Package.Agent.Tests;

extern alias LocalWorker;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using LocalWorker::Sunder.Package.Agent.Execution.Local;

public sealed partial class AgentSourceArtifactMigrationTests
{
    [AgentPublicSourceMigrationFact]
    public async Task ShellGeneratedRoles_ExerciseSelectedExecutionContract()
    {
        var shell = CanonicalPackageRoles.Source("Tools.Shell");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(shell, "bin", CanonicalPackageRoles.Configuration,
            "net11.0/sunder-dev/manifest/sunder-package.json")));
        var live = manifest.RootElement.GetProperty("usesContracts").EnumerateArray()
            .Any(use => use.GetProperty("contractId").GetString() == "younics.ai.agent.execution.commands");
        await VerifyShellBehavior(shell, CanonicalPackageRoles.Source("Execution.Local"), live);
        await VerifySourceGeneratedAppView("Tools.Shell");
    }

    private static async Task VerifyShellBehavior(string worker, string localWorker, bool liveCommands)
    {
        var load = new AssemblyLoadContext("shell-generated-local-execution", isCollectible: true);
        try
        {
            using var workerBytes = File.OpenRead(Path.Combine(SingleProjectRoleOutput(worker, "worker"), "Sunder.Package.Agent.Tools.Shell.dll"));
            var runtime = load.LoadFromStream(workerBytes);
            AssertExecutionToolSemanticOwnership(runtime);
            using var localBytes = File.OpenRead(Path.Combine(SingleProjectRoleOutput(localWorker, "worker"), "Sunder.Package.Agent.Execution.Local.dll"));
            var local = load.LoadFromStream(localBytes);
            using var package = RegressionTestPackageScope.Create();
            var root = OperatingSystem.IsMacOS() && package.RootPath.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + package.RootPath : package.RootPath;
            var localContext = new TestPackageContext("younics.ai.agent.execution.local", root, version: CurrentContractInventory.PackageVersionFor("younics.ai.agent.execution.local"), storage: package.Context.Storage);
            using var state = new RegressionTestRpcState(workerStyleProviderBoundary: true);
            var (localOptions, localLifetime, _) = CreateGeneratedWorker(local, localContext, new RegressionTestRpcClient(state, localContext.PackageId));
            await using var ownedLocal = localLifetime;
            var targetRegistration = Assert.Single(localOptions.Providers, provider => provider.ProviderId == "local.execution.target");
            var target = new FilesTargetProbe(targetRegistration.Handler);
            var commandRegistration = localOptions.Providers.SingleOrDefault(provider => provider.ProviderId == "local.execution.target.commands");
            Assert.Equal(liveCommands, commandRegistration is not null);
            var commandTarget = commandRegistration is null ? null : new FilesTargetProbe(commandRegistration.Handler);
            var localActivation = Guid.NewGuid();
            var descriptor = CurrentPublicRpcDescriptors.Get(RegressionTestBindings.ExecutionTargets);
            foreach (var provider in localOptions.Providers)
            {
                var contract = provider.ProviderId == "local.presentation" ? CurrentPrivateRpcDescriptors.Get("younics.ai.agent.execution.local.presentation") : CurrentPublicRpcDescriptors.Get(provider.ContractId);
                var handler = provider.ProviderId switch
                {
                    "local.execution.target" => target,
                    "local.execution.target.commands" => commandTarget!,
                    _ => provider.Handler,
                };
                state.Add(localContext.PackageId, contract, handler, handler, Noop.Instance, provider.ProviderId, localContext.Version, localActivation);
            }
            var localRpc = new RegressionTestRpcClient(state, localContext.PackageId);
            await using var targetReceiver = new GeneratedServiceTestScope(localRpc);
            var targetProvider = Assert.Single((await targetReceiver.Providers<AgentServices.IExecutionTargetService>().ListAsync()).Providers,
                provider => provider.ProviderId == "local.execution.target");
            var targetReference = targetProvider.Reference;
            var workspaceRoot = Directory.CreateDirectory(Path.Combine(root, "workspace with spaces")).FullName;
            var outsideRoot = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            var now = DateTimeOffset.UtcNow;
            var workspace = new AgentWorkspaceRecord("workspace.shell", "Shell artifact", null, now, now,
                [new("path.shell", "workspace.shell", workspaceRoot, true, 0, now, now)]);
            var binding = new AgentWorkspaceBindingRecord("binding.shell", workspace.WorkspaceId, RegressionTestBindings.ExecutionTargets, "local", "primary-execution-target", true, 0, now, now);
            var shellPath = OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("COMSPEC")! : "/bin/sh";
            var syntax = OperatingSystem.IsWindows() ? AgentShellSyntaxKinds.Cmd : AgentShellSyntaxKinds.PosixSh;
            var settings = await Local("local.presentation", "presentation", "get-settings", new { });
            var saved = await Local("local.presentation", "presentation", "save-shells", new
            {
                expectedShellCatalogRevision = settings.GetProperty("shellCatalogRevision").GetInt64(),
                shells = new[] { new { shellId = "artifact.shell", displayName = "Artifact shell", executablePath = shellPath, syntaxKind = syntax, isDetected = false } },
            });
            Assert.True(saved.GetProperty("success").GetBoolean());
            Assert.True((await Local("local.workspace.editor", "workspace-editor", "save-section", new
            {
                context = new AgentWorkspaceEditorContext(
                    AgentRoleBoundary.As<AgentApp::Sunder.Package.Agent.Contracts.Models.AgentWorkspaceRecord>(workspace), "local", binding.BindingId),
                request = new AgentEditorSaveRequest("local-execution-settings", new Dictionary<string, AgentEditorFieldValue> { ["shell"] = new("artifact.shell") }),
            })).GetProperty("success").GetBoolean());
            var sessionId = Guid.NewGuid(); var runId = Guid.NewGuid();
            var execution = new AgentToolExecutionContext(sessionId, "profile.shell", workspace, binding, RunId: runId, RunRevision: 1, ToolCallId: "call.shell") { TranscriptEpoch = 1 };
            var targetContext = new AgentExecutionTargetContext(sessionId, execution.ProfileId, workspace, binding);
            var generation = await targetProvider.Service.ConfigurationGenerationAsync(targetContext);
            execution = execution with { ExecutionTarget = targetReference, ExecutionTargetConfigurationGeneration = generation };
            var observer = new FilesRpcObserver(new RegressionTestRpcClient(state, "younics.ai.agent.tools.shell"), "execute-shell");
            Assert.Null(runtime.GetType("Sunder.Package.Agent.Tools.Shell.ShellWorkerComposition"));
            Assert.Null(runtime.GetType("Sunder.Package.Agent.Tools.Shell.ShellWorkerBindings"));
            var context = new TestPackageContext("younics.ai.agent.tools.shell", root, version: CurrentContractInventory.PackageVersionFor("younics.ai.agent.tools.shell"), storage: package.Context.Storage);
            var (options, lifetime, services) = CreateGeneratedWorker(runtime, context, observer);
            await using var owned = lifetime;
            Assert.Null(options.Composition);
            Assert.Null(runtime.GetType("Sunder.Package.Agent.Tools.Shell.Rpc.ShellExecutionBindings"));
            Assert.NotNull(services.GetService(runtime.GetType("Sunder.Package.Agent.Tools.Shell.ShellToolSource", true)!));
            var registrations = options.Providers.ToDictionary(provider => provider.ProviderId);
            Assert.Equal(new[] { "shell.commands", "shell.permissions", "shell.prompt.context", "shell.tools" }, registrations.Keys.Order(StringComparer.Ordinal));
            foreach (var provider in options.Providers)
            {
                var expected = provider.ProviderId == "shell.commands" ? CurrentPrivateRpcDescriptors.Get(provider.ContractId)
                    : CurrentPublicRpcDescriptors.Get(provider.ContractId);
                Assert.Equal(expected.Sha256, provider.DescriptorSha256); Assert.Equal(expected.AbiSha256, provider.AbiSha256);
                state.Add("younics.ai.agent.tools.shell", expected, provider.Handler, provider.Handler, Noop.Instance, provider.ProviderId, context.Version);
            }
            var host = new RegressionTestRpcClient(state, "younics.ai.agent");
            await using var toolReceiver = new GeneratedServiceTestScope(host);
            var toolSource = Assert.Single((await toolReceiver.Providers<AgentServices.IToolSourceService>().ListAsync()).Providers,
                provider => provider.ProviderId == "shell.tools").Service;
            Assert.Empty(observer.Scopes); Assert.Equal(0, observer.ActiveWatches);
            Assert.Null(options.OnActivated);
            Assert.Equal("ready", (await Ready()).GetProperty("status").GetString());
            Assert.Equal("ready", (await Ready(toolId: "bash")).GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, (await Ready(toolId: "unknown")).ValueKind);
            var discovery = new AgentToolSourceContext(sessionId, null, workspace, binding)
                { ExecutionTarget = targetReference, ExecutionTargetConfigurationGeneration = generation };
            var tools = await toolSource.ListToolsAsync(discovery);
            var tool = Assert.Single(tools);
            Assert.Equal("shell", tool.ToolId); Assert.False(tool.IsReadOnly);
            Assert.Contains("bash", tool.Aliases ?? []);
            Assert.Equal(liveCommands, AdvertisesForegroundWait(tool));
            Assert.Equal(liveCommands, tool.RuntimeInstructions!.Contains("sunder:serve", StringComparison.Ordinal));
            var descriptorDiscovery = discovery with { ExecutionTarget = null };
            Assert.Equal(liveCommands, AdvertisesForegroundWait(Assert.Single(await toolSource.ListToolsAsync(descriptorDiscovery))));
            Assert.False(AdvertisesForegroundWait(Assert.Single(await toolSource.ListToolsAsync(new(null, null)))));
            var permissionClient = Assert.Single((await toolReceiver.Providers<AgentServices.IPermissionSurfaceService>().ListAsync()).Providers).Service;
            var promptClient = Assert.Single((await toolReceiver.Providers<AgentServices.IPromptContextContributorService>().ListAsync()).Providers).Service;
            var action = Assert.Single((await permissionClient.DescribeAsync()).Actions);
            Assert.Equal("shell.execute", action.ActionId);
            Assert.Equal(AgentPermissionDecision.Ask, Assert.Single(action.Boundaries).DefaultDecision);
            var echo = OperatingSystem.IsWindows() ? "echo artifact" : "printf artifact";
            var permission = await toolSource.PermissionAsync(execution, new("shell", JsonSerializer.Serialize(new { command = echo })));
            Assert.NotNull(permission);
            Assert.Equal(AgentPermissionBoundaryIds.SelectedExecutionTarget, permission.BoundaryId); Assert.True(permission.IsMutation);
            Assert.Equal(echo, permission.Command); Assert.Empty(permission.ResourceCapabilities);
            Assert.Null(await toolSource.PreflightAsync(execution, new("shell", JsonSerializer.Serialize(new { command = echo }))));
            if (commandTarget is not null)
            {
                var serve = await toolSource.PermissionAsync(execution,
                    new("shell", """{"command":"sunder:serve 8765","workingDirectory":"public"}"""));
                Assert.Equal("shell.execute", serve!.ActionId);
                Assert.True(serve.IsMutation);
                Assert.Contains("public", serve.Summary);
                Assert.Contains("http://127.0.0.1:8765/", serve.Summary);
                await VerifyLiveShellCommand(workspaceRoot, execution, context, state, commandTarget, target, Execute);
                await VerifyRunOwnedShell(workspaceRoot, workspace, binding, state, commandTarget);

                var serverArgs = new { command = "sunder:serve 8765", workingDirectory = "public" };
                var direct = ShellRunContext(execution, "server-direct", context.PackageId);
                Assert.Equal("shell-live-unavailable", (await Execute("shell", serverArgs, direct)).ErrorCode);
                var ownedServer = direct with
                {
                    ResourceOperation = direct.ResourceOperation! with { ActionId = AgentShellCommandReservation.ReserveAction },
                };
                // A 2.2.1 execution target supports tickets but not managed sites.
                target.OmittedFacet = "loopback-server";
                try
                {
                    var calls = commandTarget.Calls.Count;
                    var liveOnly = Assert.Single(await toolSource.ListToolsAsync(descriptorDiscovery));
                    Assert.True(AdvertisesForegroundWait(liveOnly));
                    Assert.DoesNotContain("sunder:serve", liveOnly.RuntimeInstructions!);
                    Assert.Equal("shell-live-unavailable", (await Execute("shell", serverArgs, ownedServer)).ErrorCode);
                    Assert.Equal(calls, commandTarget.Calls.Count);
                }
                finally { target.OmittedFacet = null; }

                await state.RetireAsync(commandTarget).WaitAsync(TimeSpan.FromSeconds(10));
                var missingIssuer = Assert.Single(await toolSource.ListToolsAsync(descriptorDiscovery));
                Assert.False(AdvertisesForegroundWait(missingIssuer));
                Assert.DoesNotContain("sunder:serve", missingIssuer.RuntimeInstructions!);
                Assert.Equal("shell-live-unavailable", (await Execute("shell", serverArgs, ownedServer)).ErrorCode);
                var replacement = new FilesTargetProbe(commandRegistration!.Handler);
                state.Add(localContext.PackageId, CurrentPublicRpcDescriptors.Get(commandRegistration.ContractId),
                    replacement, replacement, Noop.Instance, commandRegistration.ProviderId, localContext.Version, Guid.NewGuid());
                var wrongActivation = Assert.Single(await toolSource.ListToolsAsync(discovery));
                Assert.False(AdvertisesForegroundWait(wrongActivation));
                Assert.DoesNotContain("sunder:serve", wrongActivation.RuntimeInstructions!);
                Assert.Equal("shell-live-unavailable", (await Execute("shell", serverArgs, ownedServer)).ErrorCode);
                Assert.Empty(replacement.Calls);
            }
            target.EmptyFacets = true;
            try
            {
                var legacyTool = Assert.Single(await toolSource.ListToolsAsync(descriptorDiscovery));
                Assert.False(AdvertisesForegroundWait(legacyTool));
                Assert.DoesNotContain("foregroundWaitSeconds", legacyTool.RuntimeInstructions!);
                Assert.DoesNotContain("sunder:serve", legacyTool.RuntimeInstructions!);
                var unary = ShellRunContext(execution, "unary-call", context.PackageId);
                Assert.False((await Execute("shell", new { command = echo }, unary)).IsError);
                var callCount = target.Calls.Count(call => call.Method == "execute-shell");
                // A v1 foreground receipt has no ticket and stores both issuer
                // counters as zero. A retry reads that result without dispatch.
                var id = AgentShellCommandReservation.IdFor(sessionId, runId, 1, "unary-call");
                var key = $"shell.command.v1.{id:N}";
                var json = await context.Storage.State.GetValueAsync(key);
                using var receipt = JsonDocument.Parse(json!);
                Assert.Equal(JsonValueKind.Null, receipt.RootElement.GetProperty("TicketId").ValueKind);
                Assert.Equal(0, receipt.RootElement.GetProperty("TargetEpoch").GetInt64());
                Assert.Equal(0, receipt.RootElement.GetProperty("TargetGeneration").GetInt64());
                var originalV1 = receipt.RootElement.EnumerateObject().Where(item => item.Name != "HasCommandFile")
                    .ToDictionary(item => item.Name, item => item.Value);
                await context.Storage.State.SetValueAsync(key, JsonSerializer.Serialize(originalV1));
                Assert.Equal("artifact", (await Execute("shell", new { command = echo }, unary)).Content!.Trim());
                Assert.Equal("shell-live-unavailable", (await Execute("shell", new { command = echo, foregroundWaitSeconds = 0 },
                    ShellRunContext(execution, "live-not-selected", context.PackageId))).ErrorCode);
                Assert.Equal("shell-live-unavailable", (await Execute("shell", new { command = "sunder:serve 8765", workingDirectory = "." },
                    ShellRunContext(execution, "server-not-selected", context.PackageId))).ErrorCode);
                Assert.Equal(callCount, target.Calls.Count(call => call.Method == "execute-shell"));
            }
            finally { target.EmptyFacets = false; }
            var session = new AgentSessionContextRecord(sessionId, "profile.shell", "Shell", "Shell", AgentSessionState.Active);
            var run = new AgentRunContextRecord(runId, 1, AgentRunStatus.Running, false, now);
            var prompt = await promptClient.ContributeAsync(new AgentPromptContextRequest(
                session, run, new(session, run, "Run a command"), [], [],
                new("GeneralFact", "shell", MaxEntryCount: 2, MaxChars: 1000))
            {
                Workspace = workspace, ExecutionBinding = binding, ExecutionTarget = targetReference,
                AvailableTools = tools, TranscriptEpoch = 1,
            });
            Assert.NotNull(prompt);
            var block = Assert.Single(prompt.Blocks);
            Assert.Equal(AgentContextTrust.Untrusted, block.Trust);
            Assert.Equal((await targetProvider.Service.ShellAsync(targetContext)).Description, block.Content);
            await promptClient.AcknowledgeAsync(new AgentPromptContextReceipt(sessionId, runId, 1, []));
            foreach (var args in new object[] { new { command = echo, timeoutSeconds = 0 }, new { command = echo, timeoutSeconds = 86401 }, new { workingDirectory = workspaceRoot }, new { command = echo, timeoutSeconds = "invalid" } })
            {
                var before = target.Calls.Count(call => call.Method == "execute-shell");
                var result = await Execute("shell", args);
                Assert.Equal("shell-arguments-invalid", result.ErrorCode);
                Assert.Equal(before, target.Calls.Count(call => call.Method == "execute-shell"));
                Assert.All(observer.Scopes, scope => Assert.True(scope.Disposed));
            }
            var executed = await Execute("bash", new { command = echo, workingDirectory = workspaceRoot, timeoutSeconds = "5" });
            Assert.False(executed.IsError, executed.Content); Assert.Equal("artifact", executed.Content!.Trim()); Assert.True(executed.RequiresPromptContextRefresh);
            Assert.Equal(5, target.Calls.Last(call => call.Method == "execute-shell").Request.GetProperty("request").GetProperty("timeoutSeconds").GetInt32());
            var failed = await Execute("shell", new { command = "exit 7" });
            Assert.True(failed.IsError); Assert.Equal(AgentToolResultErrorCodes.ShellNonZeroExit, failed.ErrorCode); Assert.True(failed.RequiresPromptContextRefresh);
            var presentation = await toolSource.PresentationAsync(new AgentToolPresentationRequest("bash", JsonSerializer.Serialize(new { command = echo }), executed.Summary, executed.Content, null, null, false, null, executed.BackendId));
            Assert.Contains(echo, presentation!.DetailMarkdown!, StringComparison.Ordinal);
            var marker = Path.Combine(workspaceRoot, "must-not-run");
            var mark = OperatingSystem.IsWindows() ? $"echo unexpected > \"{marker}\"" : $"printf unexpected > '{marker}'";
            var stale = await Assert.ThrowsAsync<SunderRpcException>(() => Execute("shell", new { command = mark }, execution with { ExecutionTargetConfigurationGeneration = "changed-generation" }));
            AssertUnsafeHandlerFailure(stale); Assert.False(File.Exists(marker));
            var wrong = await Execute("shell", new { command = mark }, execution with { ExecutionBinding = binding with { ContributionId = "different-target" } });
            Assert.Equal("shell-target-required", wrong.ErrorCode); Assert.False(File.Exists(marker));
            var pwd = OperatingSystem.IsWindows() ? "cd" : "pwd";
            AssertUnsafeHandlerFailure(await Assert.ThrowsAsync<SunderRpcException>(() => Execute("shell", new { command = pwd, workingDirectory = outsideRoot })));
            var outside = await Execute("shell", new { command = pwd, workingDirectory = outsideRoot }, execution with { AllowOutsideConfiguredScope = true });
            Assert.False(outside.IsError, outside.Content); Assert.Contains(outsideRoot, outside.Content!, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(marker));
            target.DisableShell = true; Assert.Equal("failed", (await Ready()).GetProperty("status").GetString()); target.DisableShell = false;
            observer.LookupFailure = SunderRpcErrorKind.PermissionDenied;
            Assert.True((await Assert.ThrowsAsync<SunderRpcException>(() => Ready())).IsHandlerFailure); observer.LookupFailure = null;
            observer.InvalidateAfterInvoke = true;
            var onceMarker = Path.Combine(workspaceRoot, "post-dispatch-once");
            var once = OperatingSystem.IsWindows() ? $"echo x>>\"{onceMarker}\"" : $"printf x >> '{onceMarker}'";
            var beforeAmbiguous = target.Calls.Count(call => call.Method == "execute-shell");
            var uncertain = await Assert.ThrowsAsync<SunderRpcException>(() => Execute("shell", new { command = once }));
            // The nested command completed, but its generated post-Invoke identity
            // check failed. Preserve ambiguity across the process-provider boundary;
            // it is not a safe PackageUnavailable result and cannot justify replay.
            AssertUnsafeHandlerFailure(uncertain);
            Assert.Equal(beforeAmbiguous + 1, target.Calls.Count(call => call.Method == "execute-shell"));
            var dispatched = target.Calls.Last(call => call.Method == "execute-shell").Response;
            Assert.True(dispatched.GetProperty("exitCode").GetInt32() == 0, dispatched.GetProperty("output").GetString());
            Assert.Equal("x", (await File.ReadAllTextAsync(onceMarker)).TrimEnd('\r', '\n'));
            observer.InvalidateAfterInvoke = false; observer.Transform = null;
            if (!OperatingSystem.IsWindows())
                await VerifyShellProcesses(workspaceRoot, Execute, async () =>
                {
                    await state.RetireAsync(target).WaitAsync(TimeSpan.FromSeconds(10));
                    target = new FilesTargetProbe(targetRegistration.Handler);
                    state.Add(localContext.PackageId, descriptor, target, target, Noop.Instance, targetRegistration.ProviderId, localContext.Version);
                    Assert.Equal("failed", (await Ready()).GetProperty("status").GetString());
                    targetReference = Assert.Single((await targetReceiver.Providers<AgentServices.IExecutionTargetService>().ListAsync()).Providers,
                        provider => provider.ProviderId == "local.execution.target").Reference;
                    execution = execution with { ExecutionTarget = targetReference };
                    Assert.Equal("ready", (await Ready()).GetProperty("status").GetString());
                 }, () => Task.WhenAll(registrations.Values.Select(provider => state.RetireAsync(provider.Handler))));
            await lifetime.DisposeAsync(); await lifetime.DisposeAsync();
            Assert.Equal(0, observer.ActiveWatches); observer.AssertScopedOperations();
            Assert.NotEmpty(observer.Scopes); Assert.All(observer.Scopes, scope => Assert.True(scope.Disposed));
            Assert.All(observer.Scopes, scope => Assert.InRange(scope.DeadlineUtc - scope.CreatedAtUtc,
                TimeSpan.Zero, TimeSpan.FromMinutes(5)));

            async Task<JsonElement> Local(string id, string service, string method, object request)
            {
                var provider = Assert.Single(state.Discover(localOptions.Providers.Single(value => value.ProviderId == id).ContractId).Providers);
                var json = new JsonSerializerOptions(MemoryProviderJson) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };
                return await localRpc.InvokeAsync(provider.Endpoint, service, method, JsonSerializer.SerializeToElement(request, json)).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
            async Task<JsonElement> Ready(string toolId = "shell") => JsonSerializer.SerializeToElement(await toolSource.GetReadinessAsync(toolId,
                new(sessionId, null, workspace, binding) { ExecutionTarget = targetReference, ExecutionTargetConfigurationGeneration = generation }), MemoryProviderJson);
            async Task<AgentToolResult> Execute(string toolId, object args, AgentToolExecutionContext? supplied = null, CancellationToken token = default)
                => await toolSource.ExecuteAsync(supplied ?? execution, new(toolId, JsonSerializer.Serialize(args)), token);
            static bool AdvertisesForegroundWait(AgentToolDescriptor descriptor)
            {
                using var schema = JsonDocument.Parse(descriptor.ArgumentsJsonSchema!);
                return schema.RootElement.GetProperty("properties").TryGetProperty("foregroundWaitSeconds", out _);
            }
        }
        finally { load.Unload(); }
    }
}
