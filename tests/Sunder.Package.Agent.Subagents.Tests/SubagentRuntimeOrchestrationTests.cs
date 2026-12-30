extern alias AgentWorker;
extern alias SubagentsWorker;

using System.Text.Json;
using Microsoft.Extensions.AI;
using AgentWorker::Sunder.Package.Agent.Contracts.Contracts;
using AgentWorker::Sunder.Package.Agent.Contracts.Models;
using AgentWorker::Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Sdk.Stacks;
using Sunder.Sdk.Logging;
using Xunit;

namespace Sunder.Package.Agent.Tests;

using SubagentsWorker::Sunder.Package.Agent.Subagents.Models;
using SubagentsWorker::Sunder.Package.Agent.Subagents.Services;
using SubagentModels = SubagentsWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Operation = SubagentsWorker::Sunder.Package.Agent.Subagents.Runtime.WorkspaceSubagentOperation;
using IChatProviderService = SubagentsWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Chat_Provider.IChatProviderService;
using IRunControlService = SubagentsWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Run_Control.IRunControlService;
using ISelectableCapabilityProviderService = SubagentsWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Selectable_Capability_Provider.ISelectableCapabilityProviderService;
using IToolSourceService = SubagentsWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Tool_Source.IToolSourceService;

public sealed class SubagentRuntimeOrchestrationTests
{
    [Fact]
    public void WorkspaceSubagentsAreAvailableImmediatelyAndEditsAreBoundToFileBytesAndRoot()
    {
        using var scope = RegressionTestPackageScope.Create();
        var root = Path.Combine(scope.RootPath, "checkout");
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var folder = Directory.CreateDirectory(Path.Combine(root, ".sunder", "subagents")).FullName;
        var workspace = new SubagentModels.AgentWorkspaceRecord
        {
            WorkspaceId = "project", DisplayName = "Project", Description = null, CreatedAtUtc = default, UpdatedAtUtc = default,
            Documents = [], Paths = [new() { PathId = "root", WorkspaceId = "project", HostPath = root,
                IsDefault = true, SortOrder = 0, CreatedAtUtc = default, UpdatedAtUtc = default }],
        };
        var path = Path.Combine(folder, "qa.json");
        const string original = """{"displayName":"QA","description":"Test the build","instructions":"Read the log"}""";
        File.WriteAllText(path, original);
        File.WriteAllText(Path.Combine(folder, "privileged.json"), """{"displayName":"QA","isInternal":true}""");
        File.WriteAllText(Path.Combine(folder, "nested.json"), """{"displayName":"QA","capabilities":[{"kind":"subagent","capabilityId":"other","sourceId":"younics.ai.agent.subagents"}]}""");
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(folder, "link.json"), path);
        var service = new SubagentService(new SubagentStore(scope.Context));
        var editor = service.WorkspaceSubagents(workspace, default);
        Assert.NotNull(editor.WorkspaceWarning);
        var initial = Assert.Single(editor.Subagents!);
        Assert.True(SubagentService.IsUsable(initial));
        Assert.Equal("Read the log", initial.Instructions);
        var modified = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, original.Replace("log", "map", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, modified);
        var changed = Assert.Single(service.WorkspaceSubagents(workspace, default).Subagents!);
        Assert.Equal(initial.SubagentId, changed.SubagentId);
        Assert.NotEqual(initial.WorkspaceDigest, changed.WorkspaceDigest);
        Assert.Equal("Read the map", changed.Instructions);
        Assert.Throws<SubagentOwnerOperationException>(() => service.ChangeWorkspaceSubagent(workspace,
            new(Operation.Save, initial.SubagentId, initial.WorkspaceDigest,
                new(initial.SubagentId, "QA", "Old draft", null, null, null, [], null))));
        var saved = service.ChangeWorkspaceSubagent(workspace, new(Operation.Save, changed.SubagentId, changed.WorkspaceDigest,
            new(changed.SubagentId, "QA", "Check builds", "Inspect results", null, null, [], null)))!;
        Assert.True(SubagentService.IsUsable(saved));
        Assert.DoesNotContain("Read the map", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal(saved.SubagentId, Assert.Single(service.WorkspaceSubagents(workspace, default).Subagents!).SubagentId);
        Assert.Throws<InvalidDataException>(() => service.ImportSubagent(saved));
        var global = service.CreateSubagent("QA");
        Assert.Null(SubagentDescriptorSchema.ResolveEnabledSubagent([saved, global], "QA"));
        Assert.Equal(saved, SubagentDescriptorSchema.ResolveEnabledSubagent([saved, global], saved.SubagentId));
        var moved = workspace with { Paths = [workspace.Paths[0] with { PathId = "replacement" }] };
        Assert.NotEqual(saved.SubagentId, Assert.Single(service.WorkspaceSubagents(moved, default).Subagents!).SubagentId);
        Assert.Throws<SubagentOwnerOperationException>(() => service.ChangeWorkspaceSubagent(moved,
            new(Operation.Delete, saved.SubagentId, saved.WorkspaceDigest)));
        File.WriteAllText(path, original);
        Assert.Equal(initial.WorkspaceDigest, Assert.Single(service.WorkspaceSubagents(workspace, default).Subagents!).WorkspaceDigest);
        Assert.Throws<SubagentOwnerOperationException>(() => service.ChangeWorkspaceSubagent(workspace,
            new(Operation.Delete, saved.SubagentId, saved.WorkspaceDigest)));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(global.SubagentId, Assert.Single(service.ListSubagents()).SubagentId);

        var count = Directory.GetFiles(folder, "*.json").Length;
        for (var i = count; i < 32; ++i)
            File.WriteAllText(Path.Combine(folder, $"helper-{i}.json"), """{"displayName":"Draft"}""");
        var full = service.WorkspaceSubagents(workspace, default);
        Assert.Null(full.CreationScope);
        var incomplete = full.Subagents!.First(row => row.DisplayName == "Draft");
        Assert.False(SubagentService.IsUsable(incomplete));
        Assert.Throws<SubagentOwnerOperationException>(() => service.ChangeWorkspaceSubagent(workspace,
            new(Operation.Approve, incomplete.SubagentId, incomplete.WorkspaceDigest)));
        Assert.Throws<SubagentOwnerOperationException>(() => service.ChangeWorkspaceSubagent(workspace,
            new(Operation.Create, editor.CreationScope!)));
        File.WriteAllText(Path.Combine(folder, "overflow.json"), original);
        var overflow = service.WorkspaceSubagents(workspace, default);
        Assert.Empty(overflow.Subagents!);
        Assert.Contains("32 subagents", overflow.WorkspaceWarning);
    }

    [Fact]
    public void WorkspaceSubagentListBoundsEscapedSettingsAndKeepsGlobalRows()
    {
        var global = SubagentService.NewRecord("global", "Reviewer");
        var local = global with { SubagentId = "workspace:project:root/review", Instructions = new string('<', 60_000) };
        var projection = SubagentsWorker::Sunder.Package.Agent.Subagents.Runtime.SubagentManagementService.FitEditor(
            new(Subagents: Enumerable.Repeat(local, 32).ToArray(), CreationScope: "workspace:project:root/"), [global]);
        Assert.NotNull(projection.WorkspaceWarning);
        Assert.Null(projection.CreationScope);
        Assert.InRange(projection.Subagents!.Count, 2, 32);
        Assert.Same(global, projection.Subagents[^1]);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(projection,
            SubagentsWorker::Sunder.Package.Agent.Subagents.Runtime.SubagentOwnerJson.Options).Length < 4 * 1024 * 1024);
    }

    [Fact]
    public void RequestParser_RejectsDuplicateTaskIdsWithinBatch()
    {
        var parser = new SubagentRequestParser();
        const string argumentsJson = """
            {
              "tasks": [
                { "prompt": "First", "subagent_type": "reviewer", "task_id": "shared" },
                { "prompt": "Second", "subagent_type": "researcher", "task_id": "SHARED" }
              ]
            }
            """;

        var parsed = parser.TryParseBatch(argumentsJson, out _, out var error);

        Assert.False(parsed);
        Assert.Contains("duplicate task_id", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequestParser_BackgroundRequiresAnExplicitBoolean()
    {
        const string task = "\"tasks\":[{\"prompt\":\"Inspect the map\",\"subagent_type\":\"scout\"}]";
        var parser = new SubagentRequestParser();
        Assert.True(parser.TryParseBatch("{" + task + "}", out var joined, out _));
        Assert.False(joined.Background);
        Assert.True(parser.TryParseBatch("{\"background\":true," + task + "}", out var background, out _));
        Assert.True(background.Background);
        Assert.False(parser.TryParseBatch("{\"background\":\"true\"," + task + "}", out _, out var error));
        Assert.Contains("boolean", error);
    }

    [Fact]
    public void SteeringNeedsAnExactRunIdOnTheSingleTaskTool()
    {
        var parser = new SubagentRequestParser();
        var runId = Guid.NewGuid();
        var task = JsonSerializer.Serialize(new { prompt = "Update", subagent_type = "scout", steer_run_id = runId });
        Assert.True(parser.TryParseTask(task, out var parsed, out _));
        Assert.Equal(runId, parsed.SteerRunId);
        Assert.False(parser.TryParseBatch("{\"tasks\":[" + task + "]}", out _, out _));
        foreach (var value in new[] { "null", "false", "\"scout\"", "\"00000000-0000-0000-0000-000000000000\"" })
            Assert.False(parser.TryParseTask(task.Replace($"\"{runId}\"", value), out _, out _));
    }

    [Fact]
    public void BatchRenderer_PreservesMixedTerminalAndWaitingStates()
    {
        using var scope = RegressionTestPackageScope.Create();
        var service = new SubagentService(new SubagentStore(scope.Context));
        using var catalog = new RegressionTestExtensionCatalog();
        var adapter = new SubagentPermissionStatusAdapter(
            catalog.Subagents().Providers<IToolSourceService>());
        var renderer = new SubagentBatchResultRenderer(service, new SubagentRequestParser(), adapter);
        var completed = CreateTaskResult(SubagentTaskResultState.Completed, "completed");
        var failed = CreateTaskResult(SubagentTaskResultState.Failed, "failed");
        var waiting = CreateTaskResult(SubagentTaskResultState.Waiting, "waiting");

        var result = renderer.BuildBatchResult([completed, failed, waiting]);

        Assert.False(result.IsError);
        Assert.Equal(AgentToolResultErrorCodes.ChildWaitingForApproval, result.ErrorCode);
        Assert.Contains("status=\"completed\"", result.Content, StringComparison.Ordinal);
        Assert.Contains("status=\"failed\"", result.Content, StringComparison.Ordinal);
        Assert.Contains("status=\"waiting\"", result.Content, StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(result.StructuredPayloadJson!);
        Assert.Equal(
            new[] { "completed", "failed", "waiting" },
            payload.RootElement.GetProperty("tasks").EnumerateArray()
                .Select(task => task.GetProperty("state").GetString()!)
                .ToArray());
    }

    [Fact]
    public async Task OrchestratedLoop_UsesExplicitHostInnerLoop()
    {
        var runtime = new RecordingInnerLoopRuntime();
        var loop = new OrchestratedAgentBehaviorLoop();
        using var catalog = new RegressionTestExtensionCatalog();
        var registry = new AgentRoleRunControls(typeof(AgentActiveRunRegistry).Assembly, catalog.ActiveRuns);
        var runControl = Assert.Single((await catalog.Receiver("younics.ai.agent.subagents")
            .Providers<IRunControlService>().ListAsync()).Providers).Reference;
        using var grant = registry.Open(runtime, "younics.ai.agent.subagents", out var invocationId);

        var result = await loop.RunAsync(new()
        {
            Context = CreateSubagentLoopContext(runtime.Context),
            InvocationId = invocationId,
            RunControl = runControl,
        });

        Assert.Equal(1, runtime.InvocationCount);
        Assert.Equal(SubagentModels.AgentBehaviorLoopCompletionKind.Completed, result.CompletionKind);
    }

    [Fact]
    public void ChildSessionReuse_RequiresMatchingSubagentProfile()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new RegressionTestExtensionCatalog();
        var store = new AgentLocalStore(scope.Context);
        var sessionService = new AgentSessionService(store, catalog.SessionCleaners);
        var workspaceService = new AgentWorkspaceService(store, catalog.SessionCleaners, sessionService);
        var toolService = new AgentToolService(
            sessionService,
            workspaceService,
            new AgentExecutionTargetService(catalog.ExecutionTargets),
            catalog.ToolSources,
            catalog.ObservedToolExecutions);
        var profileService = catalog.CreateProfileService(store, toolService);
        var childSessions = new AgentChildRunSessionService(sessionService, profileService);
        var parent = sessionService.CreateSession("Parent", workspaceId: "workspace");

        var first = childSessions.PrepareChildSession(
            CreateChildRequest(parent.SessionId, CreateProfile("subagent-reviewer")));
        var second = childSessions.PrepareChildSession(
            CreateChildRequest(parent.SessionId, CreateProfile("subagent-researcher")));

        Assert.NotEqual(first.ChildSession.SessionId, second.ChildSession.SessionId);
        Assert.Equal(2, sessionService.ListSessions().Count(session =>
            session.ParentSessionId == parent.SessionId
            && string.Equals(session.TaskId, "shared-task", StringComparison.OrdinalIgnoreCase)));

        static AgentChildRunRequest CreateChildRequest(Guid parentSessionId, AgentProfileRecord profile)
            => new(
                parentSessionId,
                Guid.NewGuid(),
                1,
                Guid.NewGuid().ToString("N"),
                "workspace",
                "shared-task",
                profile,
                "Do the work.",
                profile.DisplayName);

        static AgentProfileRecord CreateProfile(string profileId)
        {
            var now = DateTimeOffset.UtcNow;
            return new AgentProfileRecord(
                profileId,
                profileId,
                null,
                null,
                "provider",
                "model",
                null,
                null,
                now,
                now,
                [],
                [],
                "default",
                IsInternal: true);
        }
    }

    [Fact]
    public async Task ChildRuntimeProfileIdentity_IsQualifiedByConcurrentParentSnapshots()
    {
        var now = DateTimeOffset.UtcNow;
        var subagent = CreateSubagent("reviewer");
        SubagentModels.AgentProfileRecord Parent(string id, string model)
        {
            var timestamp = new Sunder.Sdk.Rpc.SunderRpcOffsetDateTime(now.ToString("O"));
            return new()
            {
                ProfileId = id,
                DisplayName = id,
                ChatProviderId = "provider",
                ChatModelId = model,
                CreatedAtUtc = timestamp,
                UpdatedAtUtc = timestamp,
                ModelBindings =
                [
                    new SubagentModels.AgentProfileModelBindingRecord
                    {
                        ProfileId = id,
                        CapabilityKind = AgentModelCapabilityKinds.Chat,
                        ProviderId = "provider",
                        ModelId = model,
                        UpdatedAtUtc = timestamp,
                    },
                ],
                SelectableCapabilityAssignments = [],
                BehaviorLoopId = AgentBehaviorLoopIds.Default,
                IsInternal = false,
            };
        }

        var profiles = await Task.WhenAll(
            Task.Run(() => SubagentChildRunCoordinator.BuildChildProfile(
                Parent("parent-a", "model-a"),
                subagent)),
            Task.Run(() => SubagentChildRunCoordinator.BuildChildProfile(
                Parent("parent-b", "model-b"),
                subagent)));
        var repeated = SubagentChildRunCoordinator.BuildChildProfile(
            Parent("parent-a", "model-a"),
            subagent);

        Assert.NotEqual(profiles[0].ProfileId, profiles[1].ProfileId);
        Assert.Equal(profiles[0].ProfileId, repeated.ProfileId);
        Assert.StartsWith($"subagent-{subagent.SubagentId}-", profiles[0].ProfileId, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("[]")]
    [InlineData("{\"subagents\":[]}")]
    [InlineData("{\"version\":99,\"subagents\":[],\"future\":true}")]
    public void Store_RefusesToOverwriteOldCorruptOrFutureDocuments(string existingContent)
    {
        using var scope = RegressionTestPackageScope.Create();
        var filePath = scope.Context.Storage.RoleLocalWorkspace.GetLocalPath("subagents/subagents.json");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, existingContent);
        var store = new SubagentStore(scope.Context);

        Assert.ThrowsAny<Exception>(() => store.List());
        Assert.ThrowsAny<Exception>(() => store.Save(CreateSubagent("new-agent")));
        Assert.Equal(existingContent, File.ReadAllText(filePath));
    }

    [Fact]
    public void Store_PreservesUnknownFieldsWhenUpdatingCurrentDocument()
    {
        using var scope = RegressionTestPackageScope.Create();
        var filePath = scope.Context.Storage.RoleLocalWorkspace.GetLocalPath("subagents/subagents.json");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var existing = CreateSubagent("agent-1");
        var serialized = JsonSerializer.Serialize(existing, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(filePath, $$"""
            {
              "version": 1,
              "futureRoot": { "enabled": true },
              "subagents": [
                {{serialized[..^1]}}, "futureRecord": 42 }
              ]
            }
            """);
        var store = new SubagentStore(scope.Context);

        store.Save(existing with { DisplayName = "Updated" });

        using var document = JsonDocument.Parse(File.ReadAllText(filePath));
        Assert.True(document.RootElement.GetProperty("futureRoot").GetProperty("enabled").GetBoolean());
        var stored = Assert.Single(document.RootElement.GetProperty("subagents").EnumerateArray());
        Assert.Equal(42, stored.GetProperty("futureRecord").GetInt32());
        Assert.Equal("Updated", stored.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Store_ConcurrentInstancesDoNotLoseSaves()
    {
        using var scope = RegressionTestPackageScope.Create();
        const int saveCount = 24;
        var stores = Enumerable.Range(0, saveCount)
            .Select(_ => new SubagentStore(scope.Context))
            .ToArray();

        await Task.WhenAll(stores.Select((store, index) => Task.Run(() =>
            store.Save(CreateSubagent($"agent-{index:00}")))));

        var records = new SubagentStore(scope.Context).List();
        Assert.Equal(saveCount, records.Count);
        Assert.Equal(saveCount, records.Select(record => record.SubagentId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Store_WaitsForExclusivePersistenceLease()
    {
        using var scope = RegressionTestPackageScope.Create();
        var store = new SubagentStore(scope.Context);
        store.Activate();
        var lockPath = scope.Context.Storage.RoleLocalWorkspace.GetLocalPath("subagents/subagents.json.lock");
        using var externalLease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var save = Task.Run(() => store.Save(CreateSubagent("blocked")));
        await Task.Delay(100);
        Assert.False(save.IsCompleted);

        externalLease.Dispose();
        await save.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("blocked", Assert.Single(store.List()).SubagentId);
    }

    [Fact]
    public async Task StackImport_ReportsStoreFailureWithoutPartialImport()
    {
        using var scope = RegressionTestPackageScope.Create();
        var filePath = scope.Context.Storage.RoleLocalWorkspace.GetLocalPath("subagents/subagents.json");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        const string corruptContent = "{broken";
        File.WriteAllText(filePath, corruptContent);
        var service = new SubagentService(new SubagentStore(scope.Context));
        using var catalog = new RegressionTestExtensionCatalog();
        var contributor = new SubagentStackContributor(
            service,
            scope.Context,
            catalog.Subagents().Providers<IChatProviderService>(),
            catalog.Subagents().Providers<ISelectableCapabilityProviderService>());
        const string fragmentId = "subagent.reviewer";
        const string subagentId = "reviewer";
        var fragment = new StackFragmentImport(
            fragmentId,
            "younics.ai.agent.subagents",
            contributor.ContributorId,
            "younics.ai.agent.subagents/subagent",
            1,
            "Reviewer",
            """
            {
              "subagentId": "reviewer",
              "displayName": "Reviewer",
              "description": "Reviews changes.",
              "instructions": "Report defects.",
              "selectableCapabilityAssignments": []
            }
            """);

        var result = await contributor.ImportAsync(new StackImportRequest(
            [fragment],
            new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            [$"subagent:{fragmentId}:{subagentId}"]));

        Assert.Equal(StackImportOutcome.Failed, result.Outcome);
        Assert.Empty(result.ImportedItems);
        Assert.Contains(result.Errors, error => error.Contains("atomic store update", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(corruptContent, File.ReadAllText(filePath));
    }

    private static SubagentTaskResult CreateTaskResult(SubagentTaskResultState state, string label)
    {
        var sessionId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new
        {
            childSessionId = sessionId,
            childSessionTitle = label,
            subagentId = label,
            subagentName = label,
            state = state.ToString().ToLowerInvariant(),
        });
        return new SubagentTaskResult(
            state,
            new SubagentModels.AgentToolResult
            {
                ToolId = SubagentConstants.DelegateTasksToolId,
                Summary = label,
                Content = label,
                StructuredPayloadJson = payload,
                BackendId = sessionId.ToString("N"),
                IsError = false,
                RequiresPromptContextRefresh = false,
                WasTruncated = false,
            });
    }

    private static SubagentModels.AgentBehaviorLoopContext CreateSubagentLoopContext(
        AgentBehaviorLoopContext context)
    {
        var session = context.Session;
        var profile = context.Profile;
        var checkpoint = context.RunningCheckpoint;
        return new()
        {
            Session = new SubagentModels.AgentSessionRecord
            {
                SessionId = session.SessionId,
                Title = session.Title,
                State = Enum.Parse<SubagentModels.AgentSessionState>(session.State.ToString(), ignoreCase: false),
                CreatedAtUtc = new Sunder.Sdk.Rpc.SunderRpcOffsetDateTime(session.CreatedAtUtc.ToString("O")),
                UpdatedAtUtc = new Sunder.Sdk.Rpc.SunderRpcOffsetDateTime(session.UpdatedAtUtc.ToString("O")),
            },
            Profile = new SubagentModels.AgentProfileRecord
            {
                ProfileId = profile.ProfileId,
                DisplayName = profile.DisplayName,
                ChatProviderId = profile.ChatProviderId,
                ChatModelId = profile.ChatModelId,
                CreatedAtUtc = new Sunder.Sdk.Rpc.SunderRpcOffsetDateTime(profile.CreatedAtUtc.ToString("O")),
                UpdatedAtUtc = new Sunder.Sdk.Rpc.SunderRpcOffsetDateTime(profile.UpdatedAtUtc.ToString("O")),
                ModelBindings = [],
                SelectableCapabilityAssignments = [],
                IsInternal = profile.IsInternal,
            },
            ProviderId = context.ProviderId,
            ModelId = context.ModelId,
            RunCapabilities = new SubagentModels.AgentProviderRunCapabilities
            {
                SupportsNativeToolCalling = context.RunCapabilities.SupportsNativeToolCalling,
                SupportsStreamingToolCalls = context.RunCapabilities.SupportsStreamingToolCalls,
                SupportsMultipleToolCalls = context.RunCapabilities.SupportsMultipleToolCalls,
                SupportsAudioInput = context.RunCapabilities.SupportsAudioInput,
                SupportsImageInput = context.RunCapabilities.SupportsImageInput,
                SupportsPdfInput = context.RunCapabilities.SupportsPdfInput,
                SupportsVideoInput = context.RunCapabilities.SupportsVideoInput,
                Summary = context.RunCapabilities.Summary,
            },
            RunId = context.RunId,
            RunRevision = context.RunRevision,
            RunningCheckpoint = new SubagentModels.AgentRunCheckpointRecord
            {
                CheckpointId = checkpoint.CheckpointId,
                SessionId = checkpoint.SessionId,
                RunRevision = checkpoint.RunRevision,
                Status = Enum.Parse<SubagentModels.AgentRunStatus>(checkpoint.Status.ToString(), ignoreCase: false),
                Summary = checkpoint.Summary,
                CreatedAtUtc = new Sunder.Sdk.Rpc.SunderRpcOffsetDateTime(checkpoint.CreatedAtUtc.ToString("O")),
            },
            RunStartedAtUtc = new Sunder.Sdk.Rpc.SunderRpcOffsetDateTime(context.RunStartedAtUtc.ToString("O")),
            UserMessage = context.UserMessage,
            UserTurnId = context.UserTurnId,
        };
    }

    private static SubagentRecord CreateSubagent(string id)
    {
        var now = DateTimeOffset.UtcNow;
        return new SubagentRecord(
            id,
            id,
            "Description",
            "Instructions",
            null,
            null,
            [],
            now,
            now);
    }

    private sealed class RecordingInnerLoopRuntime : IAgentBehaviorLoopRuntime, IAgentInnerBehaviorLoopRuntime
    {
        public int InvocationCount { get; private set; }

        public AgentBehaviorLoopContext Context { get; } = CreateContext();

        public ValueTask<AgentBehaviorLoopResult> RunDefaultLoopAsync(
            AgentBehaviorLoopContext context,
            CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            var checkpoint = new AgentRunCheckpointRecord(
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                AgentRunStatus.Completed,
                "Completed.",
                DateTimeOffset.UtcNow);
            return ValueTask.FromResult(new AgentBehaviorLoopResult(checkpoint, AgentBehaviorLoopCompletionKind.Completed));
        }

        public bool IsCurrentRun() => true;

        public IReadOnlyList<AgentTurnRecord> ListTurns() => [];

        public IReadOnlyList<AgentTurnRecord> ListRecentTurns(int limit) => [];

        public ValueTask<AgentBehaviorInstructionContext> BuildInstructionContextAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<AgentRuntimeTool>> ListReadyToolsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IChatClient> CreateChatClientAsync(
            AgentChatClientContext context,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public AgentRunCheckpointRecord SaveCheckpoint(AgentRunStatus status, string? summary)
            => throw new NotSupportedException();

        public void LogEvent(
            PackageLogLevel level,
            string eventName,
            string message,
            long? elapsedMilliseconds = null,
            IReadOnlyDictionary<string, object?>? attributes = null,
            Exception? exception = null)
        {
        }

        public AgentTurnRecord UpsertAssistantTurn(AgentTurnRecord? assistantTurn, string content)
            => throw new NotSupportedException();

        public AgentTurnRecord CompleteAssistantTurn(AgentTurnRecord assistantTurn)
            => throw new NotSupportedException();

        public ValueTask PublishLifecycleEventAsync(
            AgentLifecycleEventKind kind,
            AgentRunStatus status,
            AgentTurnRecord? triggerTurn = null,
            AgentRunCheckpointRecord? checkpoint = null,
            bool isInterrupted = false,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AgentToolCallOutcome> InvokeToolAsync(
            AgentToolCallRequest toolCall,
            AgentTurnRecord? assistantTurn,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<AgentToolCallOutcome>> InvokeToolsAsync(
            IReadOnlyList<AgentToolCallRequest> toolCalls,
            AgentTurnRecord? assistantTurn,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        private static AgentBehaviorLoopContext CreateContext()
        {
            var now = DateTimeOffset.UtcNow;
            var sessionId = Guid.NewGuid();
            return new AgentBehaviorLoopContext(
                new AgentSessionRecord(sessionId, "Session", AgentSessionState.Active, now, now),
                new AgentProfileRecord("profile", "Profile", null, null, "provider", "model", null, null, now, now),
                "provider",
                "model",
                new AgentProviderRunCapabilities(false, false, false, "Subagent orchestration test."),
                Workspace: null,
                ExecutionBinding: null,
                Guid.NewGuid(),
                RunRevision: 1,
                new AgentRunCheckpointRecord(Guid.NewGuid(), sessionId, 1, AgentRunStatus.Running, "Running.", now),
                now,
                "Run the subagent orchestration test.",
                Guid.NewGuid());
        }
    }
}
