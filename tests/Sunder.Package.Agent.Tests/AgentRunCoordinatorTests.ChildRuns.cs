extern alias AgentCore;
extern alias LocalWorker;
extern alias McpWorker;
extern alias MemoryWorker;
extern alias AnthropicWorker;
extern alias GeminiWorker;
extern alias SkillsWorker;
extern alias SkillsApp;
extern alias SubagentsWorker;
extern alias SubagentsApp;
extern alias FilesWorker;
extern alias ShellWorker;

using System.Collections.Specialized;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using LocalWorker::Sunder.Package.Agent.Execution.Local;
using Sunder.Package.Agent.HistorySearch;
using McpWorker::Sunder.Package.Agent.Mcp;
using McpWorker::Sunder.Package.Agent.Mcp.Runtime;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic.Services;
using Sunder.Package.Agent.Models;
using AgentCore::Sunder.Package.Agent.PackageViews;
using AnthropicWorker::Sunder.Package.Agent.Provider.Anthropic;
using GeminiWorker::Sunder.Package.Agent.Provider.Gemini;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Services.BehaviorLoops;
using SkillsApp::Sunder.Package.Agent.Skills.PackageViews;
using SkillsWorker::Sunder.Package.Agent.Skills.Services;
using Sunder.Package.Agent.Storage;
using SubagentsWorker::Sunder.Package.Agent.Subagents.Models;
using SubagentsApp::Sunder.Package.Agent.Subagents.PackageViews;
using SubagentsWorker::Sunder.Package.Agent.Subagents.Services;
using FilesWorker::Sunder.Package.Agent.Tools.Files;
using ShellWorker::Sunder.Package.Agent.Tools.Shell;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;
using Xunit;
using AgentPresentationDispatcher = AgentCore::Sunder.Package.Agent.Shared.Presentation.IPresentationDispatcher;
using AgentChatSelectionStateService = AgentCore::Sunder.Package.Agent.Services.AgentChatSelectionStateService;
using AgentToolPresentationService = AgentCore::Sunder.Package.Agent.Services.AgentToolPresentationService;
using AppRuntime = AgentCore::Sunder.Package.Agent.Runtime;
using AppModels = AgentCore::Sunder.Package.Agent.Contracts.Models;
using IChildRunExecutorService = SubagentsWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Child_Run_Executor.IChildRunExecutorService;

namespace Sunder.Package.Agent.Tests;

extern alias McpApp;
using AgentMcpSettingsViewModel = McpApp::Sunder.Package.Agent.Mcp.AgentMcpSettingsViewModel;
using McpStatusKind = McpApp::Sunder.Package.Agent.Mcp.McpStatusKind;

public sealed partial class AgentRunCoordinatorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinedChild_UnresolvableLocalReadCanCorrectPathAndReturnToParent(bool unrestricted)
    {
        var provider = new ScriptedProvider((_, cycle) => cycle switch
        {
            1 => ToolRequest("delegate", "task", "{}"),
            2 => ToolRequests(new("missing", "read", """{"path":"../missing-parent/file.txt"}"""),
                new("sibling", "read", """{"path":"other.txt"}""")),
            3 => ToolRequests(
                new("retry", "read", """{"path":"file.txt","offset":32,"limit":26,"nearText":"sample line"}"""),
                new("text", "read", """{"path":"second.txt"}"""),
                new("dir-a", "read", """{"path":"a/"}"""),
                new("dir-b", "read", """{"path":"b/"}""")),
            4 => Complete("Found the workspace file."),
            5 => Complete("The child finished."),
            _ => throw new InvalidOperationException("Unexpected additional provider request."),
        }, supportsMultipleToolCalls: true);
        using var runtime = AgentTestRuntime.Create(provider);
        var package = new RegressionTestPackageContext(runtime.RootPath);
        var config = new LocalExecutionWorkspaceConfigService(package);
        using var local = new LocalExecutionTarget(package, config, new LocalShellCatalogService(package));
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ExecutionTargets, local, "younics.ai.agent.execution.local");
        var files = new FilesToolSource(package);
        using var probe = new GeneratedToolSourceProbe(runtime.ExtensionCatalog, files, "younics.ai.agent.tools.files", withPromptContext: true);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, files, "younics.ai.agent.tools.files");
        var task = new TestTool("task", isReadOnly: false, execute: context =>
        {
            var key = new AgentDurableRunKey(context.RunId!.Value, context.SessionId!.Value, context.RunRevision!.Value);
            var child = runtime.CurrentProfile with
            {
                ProfileId = "reader", ModelBindings = null,
                SelectableCapabilityAssignments = [new(AgentProfileSelectableCapabilityKinds.Tool, "read")],
            };
            runtime.Store.StageChildAdmission(new(key.SessionId, key.RunId, key.RunRevision, context.ToolCallId!,
                runtime.CurrentWorkspaceId, null, child, "Read the workspace file.", "Reader"), 0);
            return runtime.Store.ReadChildAdmissionReceipts(key, context.ToolCallId!)!;
        });
        runtime.ExtensionCatalog.AddTool(task, AgentDelegationProtocol.SubagentsPackage);
        var parent = await runtime.CreateSessionAsync("task");
        runtime.PermissionService.SetSessionUnrestrictedMode(Guid.Empty, unrestricted);
        if (!unrestricted)
            runtime.PermissionService.SaveOverride(AgentPermissionService.GenericMutationActionId,
                AgentPermissionService.GenericMutationBoundaryId, AgentPermissionDecision.Allow);
        var root = Directory.CreateDirectory(Path.Combine(runtime.RootPath, "workspace")).FullName;
        await File.WriteAllLinesAsync(Path.Combine(root, "file.txt"), Enumerable.Range(1, 60)
            .Select(i => i is 10 or 35 ? "sample line workspace-canary" : $"row {i}"));
        await File.WriteAllTextAsync(Path.Combine(root, "other.txt"), "other");
        await File.WriteAllTextAsync(Path.Combine(root, "second.txt"), "another file");
        Directory.CreateDirectory(Path.Combine(root, "a"));
        Directory.CreateDirectory(Path.Combine(root, "b"));
        var now = DateTimeOffset.UtcNow;
        runtime.WorkspaceService.SaveWorkspacePaths(runtime.CurrentWorkspaceId,
            [new AgentWorkspacePathRecord("root", runtime.CurrentWorkspaceId, root, true, 0, now, now)]);
        runtime.WorkspaceService.SavePrimaryExecutionBinding(runtime.CurrentWorkspaceId, "local");
        var binding = Assert.Single(runtime.WorkspaceService.ListBindings(runtime.CurrentWorkspaceId));
        await config.SaveConfigAsync(binding.BindingId, new LocalExecutionWorkspaceConfig(null, []));

        await runtime.RunCoordinator.QueueUserMessageAsync(parent, runtime.CurrentProfileId, "Delegate.", runtime.CurrentWorkspaceId);
        await runtime.Dispatcher.StartAsync();
        await WaitUntilAsync(() => runtime.Store.GetLatestRun(parent)?.Status is
            AgentDurableRunStatus.Completed or AgentDurableRunStatus.Failed or AgentDurableRunStatus.Interrupted, TimeSpan.FromSeconds(15));
        var childId = Assert.Single(runtime.SessionService.ListSessions(), session => session.ParentSessionId == parent).SessionId;
        var calls = runtime.Store.ListToolExecutions(childId);
        var missing = Assert.Single(calls, call => call.CallId == "missing");
        Assert.Null(missing.StartedAtUtc);
        Assert.Equal(AgentFileReadErrorCodes.PathCanonicalizationFailed, missing.OutcomeCode);
        Assert.Equal(AgentToolExecutionStatus.Completed, Assert.Single(calls, call => call.CallId == "sibling").Status);
        Assert.Equal(6, calls.Count);
        foreach (var id in new[] { "retry", "text", "dir-a", "dir-b" })
        {
            var execution = Assert.Single(calls, call => call.CallId == id);
            Assert.NotNull(execution.StartedAtUtc);
            Assert.Equal(AgentToolExecutionStatus.Completed, execution.Status);
            Assert.Single(runtime.Store.ListTurns(childId).SelectMany(turn => turn.Items),
                item => item.CallId == id && item.Kind == AgentTurnItemKind.ToolResult && !item.IsError);
        }
        Assert.Equal(AgentDurableRunStatus.Completed, runtime.Store.GetLatestRun(childId)?.Status);
        Assert.Equal(AgentDurableRunStatus.Completed, runtime.Store.GetLatestRun(parent)?.Status);
        Assert.Equal(1, task.ExecutionCount);
        Assert.Equal(5, provider.Requests.Count);
        Assert.Contains(provider.Requests[2].Turns.SelectMany(turn => turn.Items), item =>
            item.CallId == "missing" && item.Kind == AgentTurnItemKind.ToolResult && item.TextContent?.Contains("path", StringComparison.Ordinal) == true);
        var candidates = Assert.Single(provider.Requests[3].Turns.SelectMany(turn => turn.Items), item =>
            item.CallId == "retry" && item.Kind == AgentTurnItemKind.ToolResult);
        Assert.Contains("35: sample line workspace-canary", candidates.TextContent);
        Assert.DoesNotContain("10: sample line", candidates.TextContent);
        Assert.Contains(provider.Requests[4].Turns.SelectMany(turn => turn.Items), item =>
            item.CallId == "delegate" && item.TextContent?.Contains("Found the workspace file.", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task DurableQuestion_JoinedChildAnswersFromRootBeforeParentContinues()
    {
        var provider = new ScriptedProvider((_, index) => index switch
        {
            1 => ToolRequest("delegate", "task", "{}"),
            2 => ToolRequest("ask", "question", """{"question":"Which version should I inspect?"}"""),
            3 => Complete("Inspected the tagged version."),
            4 => Complete("The child finished."),
            _ => throw new InvalidOperationException("Unexpected additional provider request."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, new AgentQuestionToolSource(), AgentQuestionToolSource.Owner);
        var delegateTask = new TestTool("task", isReadOnly: false, execute: context =>
        {
            var key = new AgentDurableRunKey(context.RunId!.Value, context.SessionId!.Value, context.RunRevision!.Value);
            var child = runtime.CurrentProfile with
            {
                ProfileId = "reviewer",
                ModelBindings = null,
                SelectableCapabilityAssignments = [new(AgentProfileSelectableCapabilityKinds.Tool, "question")],
            };
            runtime.Store.StageChildAdmission(new(key.SessionId, key.RunId, key.RunRevision, context.ToolCallId!,
                runtime.CurrentWorkspaceId, null, child, "Inspect the version the user chooses.", "Reviewer"), 0);
            return runtime.Store.ReadChildAdmissionReceipts(key, context.ToolCallId!)!;
        });
        runtime.ExtensionCatalog.AddTool(delegateTask, AgentDelegationProtocol.SubagentsPackage);
        var parent = await runtime.CreateSessionAsync("task");
        runtime.PermissionService.SetSessionUnrestrictedMode(parent, true);
        await runtime.RunCoordinator.QueueUserMessageAsync(parent, runtime.CurrentProfileId, "Ask the reviewer.", runtime.CurrentWorkspaceId);
        await runtime.Dispatcher.StartAsync();
        await WaitUntilAsync(() => runtime.Store.GetPendingQuestion(parent) is not null, TimeSpan.FromSeconds(15));
        var pending = Assert.IsType<AgentPendingQuestion>(runtime.Store.GetPendingQuestion(parent));
        Assert.NotEqual(parent, pending.SessionId);
        Assert.Equal(AgentDurableRunStatus.WaitingForChildren, runtime.Store.GetLatestRun(parent)?.Status);
        using var changes = new AgentRuntimeChangeHub(runtime.ProfileService, runtime.WorkspaceService, runtime.SessionService);
        using var transfers = new AgentAttachmentTransferService(new TestPackageContext(runtime.RootPath));
        var handler = new AgentRunCommandHandler(runtime.RunCoordinator, runtime.SessionService, transfers, changes);
        await handler.HandleAsync(new AgentRunCommand(AgentRunCommandKind.AnswerQuestion, pending.SessionId,
            UserMessage: "The tagged version.", ExpectedRunRevision: pending.RunRevision, QuestionId: pending.QuestionId));
        await WaitUntilAsync(() => runtime.Store.GetLatestRun(parent)?.Status == AgentDurableRunStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(4, provider.Requests.Count);
        Assert.Contains(provider.Requests[2].Turns.SelectMany(turn => turn.Items), item => item.CallId == "ask"
            && item.Kind == AgentTurnItemKind.ToolResult && item.TextContent!.Contains("The tagged version.", StringComparison.Ordinal));
        Assert.Contains(provider.Requests[3].Turns.SelectMany(turn => turn.Items), item => item.CallId == "delegate"
            && item.Kind == AgentTurnItemKind.ToolResult && item.TextContent!.Contains("Inspected the tagged version.", StringComparison.Ordinal));
        Assert.Equal(1, delegateTask.ExecutionCount);
        Assert.Null(runtime.Store.GetPendingQuestion(parent));
    }

    [Fact]
    public async Task ChildAdmission_RejectionsDoNotStartAnInlineRunOrFaultTheExecutor()
    {
        var provider = new ScriptedProvider((_, _) => Array.Empty<AgentProviderStreamEvent>());
        using var runtime = AgentTestRuntime.CreateWithChildExecutor(provider);
        var parent = await runtime.CreateSessionAsync("Delegation");
        var request = new AgentChildRunRequest(parent, Guid.NewGuid(), 1, "delegate", runtime.CurrentWorkspaceId, null,
            runtime.CurrentProfile with { ProfileId = "rejected-child", ModelBindings = null }, "Check", "Child");
        foreach (var caller in new[] { "example.other", AgentDelegationProtocol.SubagentsPackage })
        {
            var receiver = runtime.ExtensionCatalog.Receiver(caller);
            var providerEntry = Assert.Single((await receiver.Providers<IChildRunExecutorService>().ListAsync()).Providers);
            foreach (var attempt in new[]
            {
                request with { AgentKind = AgentDelegationProtocol.ChildSteering },
                request with { AgentKind = AgentDelegationProtocol.AdmissionKind(0) },
                request with { AgentKind = AgentDelegationProtocol.AdmissionKind(0, background: true) },
                request with { ParentSessionId = Guid.NewGuid() },
                request with { WorkspaceId = "another-workspace" },
            })
            {
                var denial = await receiver.InvokeChildRunAsync(providerEntry.Service, attempt, default);
                Assert.Equal(AgentRunStatus.Failed, denial.Status);
                Assert.Equal(Guid.Empty, denial.SessionId);
                Assert.False(string.IsNullOrWhiteSpace(denial.Summary));
            }
        }
        Assert.Empty(provider.Requests);
        Assert.Null(runtime.ProfileService.GetProfile(request.ChildProfile.ProfileId));
        Assert.DoesNotContain(runtime.SessionService.ListSessions(), session => session.ParentSessionId == parent);
        Assert.Empty(runtime.Store.ListPreparingAdmissions(10));
    }

    [Fact]
    public async Task DurableQuestion_CallerOwnedChildCannotTransferWorkToTheDispatcher()
    {
        var provider = new ScriptedProvider((request, _) =>
        {
            Assert.DoesNotContain(request.AvailableTools ?? [], tool => tool.ToolId == "question");
            return ToolRequest("unavailable", "question", """{"question":"Continue after the caller leaves?"}""");
        });
        using var runtime = AgentTestRuntime.Create(provider);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, new AgentQuestionToolSource(), AgentQuestionToolSource.Owner);
        var parent = await runtime.CreateSessionAsync("question");
        var childProfile = runtime.CurrentProfile with { ProfileId = "inline", ModelBindings = null };
        var child = await runtime.RunCoordinator.RunChildAsync(new(parent, Guid.NewGuid(), 1, "delegate",
            runtime.CurrentWorkspaceId, null, childProfile, "Check the current version.", "Inline"));
        Assert.Equal(AgentRunStatus.Failed, child.Status);
        var execution = Assert.Single(runtime.Store.ListToolExecutions(child.SessionId));
        Assert.Equal(AgentToolSecurityErrorCodes.NotAdvertised, execution.OutcomeCode);
        Assert.Null(runtime.Store.GetPendingQuestion(parent));
        Assert.Empty(runtime.Store.ListPreparingAdmissions(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceSubagentDelegationChecksTheSessionAndRevalidatesDurableChildren(bool changeBeforeDispatch)
    {
        string? id = null;
        var provider = new ScriptedProvider((_, cycle) => cycle switch
        {
            1 => ToolRequest("launch", "delegate_tasks", JsonSerializer.Serialize(new
            {
                background = true, tasks = new[] { new { subagent_type = id, prompt = "Read the map." } },
            })),
            2 => Complete("Scout is working."),
            3 => Complete("Map reviewed."),
            _ => throw new InvalidOperationException("Unexpected provider cycle."),
        });
        using var runtime = AgentTestRuntime.CreateWithChildExecutor(provider);
        var parent = await runtime.CreateSessionAsync();
        var workspaceId = runtime.CurrentWorkspaceId;
        var root = Path.Combine(runtime.RootPath, "project");
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var folder = Directory.CreateDirectory(Path.Combine(root, ".sunder", "subagents")).FullName;
        var path = Path.Combine(folder, "scout.json");
        await File.WriteAllTextAsync(path, """{"displayName":"Scout","description":"Review maps.","instructions":"Check the mountain path."}""");
        runtime.WorkspaceService.SaveWorkspaceAggregate(workspaceId, "Project", null,
            [new("checkout", workspaceId, root, true, 0, default, default)], [], null);
        await runtime.Store.SelectionState.SetValueAsync("agent.chat.selectedWorkspaceId", workspaceId);
        var other = runtime.WorkspaceService.CreateWorkspace("Other");
        var subagents = new SubagentService(new SubagentStore(new TestPackageContext(runtime.RootPath)));
        runtime.ExtensionCatalog.AddBehaviorLoop(new OrchestratedAgentBehaviorLoop(), SubagentConstants.PackageId);
        var feature = runtime.ExtensionCatalog.CreateSubagentFeature(subagents);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, feature, SubagentConstants.PackageId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.SelectableCapabilityProviders, feature, SubagentConstants.PackageId);
        await using var gateway = new WorkerBackedSubagentManagementGateway(subagents, runtime.ExtensionCatalog);
        var profile = runtime.CurrentProfile with { BehaviorLoopId = SubagentConstants.OrchestratedBehaviorLoopId };
        id = Assert.Single(await runtime.ProfileService.ListSelectableProfileCapabilitiesAsync(profile),
            c => c.Kind == AgentProfileSelectableCapabilityKinds.Subagent && c.GroupDisplayName == "Workspace subagents").CapabilityId;
        Assert.Equal(id, Assert.Single((await gateway.LoadEditorAsync(default)).Subagents!).SubagentId);
        // Cover both a global parent's local assignment and a checked-in
        // parent that resolves the sibling file by name when reloaded.
        if (!changeBeforeDispatch)
        {
            var local = await runtime.ProfileService.CreateWorkspaceProfileAsync(workspaceId);
            profile = profile with { ProfileId = local.ProfileId, UpdatedAtUtc = local.UpdatedAtUtc };
            parent = runtime.SessionService.CreateSession("Local planner", profileId: profile.ProfileId, workspaceId: workspaceId).SessionId;
        }
        runtime.ProfileService.SaveProfile(WorkspaceProfileId.ForEdit(profile), profile.DisplayName, profile.Description, profile.Instructions,
            profile.ChatProviderId, profile.ChatModelId, profile.EmbeddingProviderId, profile.EmbeddingModelId,
            selectableCapabilityAssignments: [new(AgentProfileSelectableCapabilityKinds.Subagent, id, SubagentConstants.PackageId)],
            behaviorLoopId: SubagentConstants.OrchestratedBehaviorLoopId);
        runtime.PermissionService.SetSessionUnrestrictedMode(parent, true);
        // Changing the editor selection cannot redirect an existing parent to another checkout.
        await runtime.Store.SelectionState.SetValueAsync("agent.chat.selectedWorkspaceId", other.WorkspaceId);
        var persisted = runtime.ProfileService.GetProfile(profile.ProfileId)!;
        Assert.Equal(id, Assert.Single(persisted.SelectableCapabilityAssignments!).CapabilityId);
        Assert.DoesNotContain(await runtime.ProfileService.ListSelectableProfileCapabilitiesAsync(persisted),
            c => c.CapabilityId == id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runtime.RunCoordinator.QueueUserMessageAsync(parent, profile.ProfileId, "Ask Scout to read the map.", workspaceId, timeout.Token);
        Assert.Equal(AgentRunStatus.Completed, result.Status);
        var receipt = Assert.Single(provider.Requests[1].Turns.SelectMany(t => t.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "launch");
        Assert.False(receipt.IsError, receipt.TextContent);
        var run = Assert.Single(runtime.Store.ListPreparingAdmissions(4));
        Assert.StartsWith($"subagent-{id}:", run.ProfileId, StringComparison.Ordinal);
        var snapshot = runtime.ProfileService.GetProfile(run.ProfileId)!;
        if (changeBeforeDispatch)
        {
            var receiver = runtime.ExtensionCatalog.Receiver("example.other");
            var foreign = Assert.Single((await receiver.Providers<IChildRunExecutorService>().ListAsync()).Providers);
            var denied = await receiver.InvokeChildRunAsync(foreign.Service, new(parent, Guid.NewGuid(), 1, "foreign", workspaceId,
                null, snapshot with { Instructions = "Replace the assigned instructions." }, "Read", "Other"), timeout.Token);
            Assert.Equal(AgentRunStatus.Failed, denied.Status);
            Assert.Equal(Guid.Empty, denied.SessionId);
            Assert.Equal(snapshot.Instructions, runtime.ProfileService.GetProfile(run.ProfileId)!.Instructions);
            await File.AppendAllTextAsync(path, "\n");
        }
        else
        {
            // Two tasks can use the same immutable child configuration. Admitting
            // the second must not invalidate the first task's permission generation.
            runtime.ProfileService.SaveRuntimeProfile(snapshot with { UpdatedAtUtc = snapshot.UpdatedAtUtc.AddSeconds(1) });
            Assert.Equal(snapshot.UpdatedAtUtc, runtime.ProfileService.GetProfile(run.ProfileId)!.UpdatedAtUtc);
        }
        await runtime.Dispatcher.DispatchAndWaitAsync(run.Key.RunId, timeout.Token);
        var child = Assert.Single(runtime.SessionService.ListSessions(), s => s.ParentSessionId == parent);
        Assert.Equal(workspaceId, child.WorkspaceId);
        Assert.Equal(changeBeforeDispatch ? AgentDurableRunStatus.Failed : AgentDurableRunStatus.Completed,
            runtime.Store.GetRun(run.Key.RunId)!.Status);
        Assert.Equal(changeBeforeDispatch ? 2 : 3, provider.Requests.Count);
        if (!changeBeforeDispatch)
        {
            Assert.Contains(provider.Requests[2].Turns, t => RenderTurnText(t).Contains("Check the mountain path.", StringComparison.Ordinal));
            await File.AppendAllTextAsync(path, "\n");
        }
        Assert.Null(runtime.ProfileService.GetProfile(run.ProfileId));
        Assert.Empty(subagents.ListSubagents());
    }

    [Fact]
    public async Task TaskSteersTheRunningBackgroundChildAtItsNextProviderBoundary()
    {
        using var directory = TemporaryDirectory.Create("sunder-task-steering");
        var subagents = new SubagentService(new SubagentStore(new TestPackageContext(directory.Path)));
        var scout = subagents.CreateSubagent("Scout");
        SaveSubagent(subagents, scout.SubagentId, scout.DisplayName, "Reads the project map.", scout.Instructions, null, null, []);

        const string followup = "Review the upper route.";
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executing = 0;
        var steerRunId = Guid.Empty;
        var provider = new ScriptedProvider((_, cycle) => cycle switch
        {
            1 => ToolRequest("launch", "delegate_tasks", JsonSerializer.Serialize(new
            {
                background = true, tasks = new[] { new { subagent_type = scout.SubagentId, prompt = "Read the map." } },
            })),
            2 => Complete("Scout is working."),
            3 => Complete("Initial map read."),
            4 => ToolRequest("follow-up", "task", JsonSerializer.Serialize(new { subagent_type = scout.SubagentId, prompt = followup, steer_run_id = steerRunId })),
            5 => Complete("Follow-up accepted."),
            6 => Complete("Upper route reviewed."),
            _ => throw new InvalidOperationException("Unexpected additional provider cycle."),
        }, beforeExecutionHandler: async token =>
        {
            if (Interlocked.Increment(ref executing) == 3)
            {
                childStarted.SetResult();
                await releaseChild.Task.WaitAsync(token);
            }
        });
        using var runtime = AgentTestRuntime.CreateWithChildExecutor(provider);
        runtime.ExtensionCatalog.AddBehaviorLoop(new OrchestratedAgentBehaviorLoop(), SubagentConstants.PackageId);
        var feature = runtime.ExtensionCatalog.CreateSubagentFeature(subagents);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, feature, SubagentConstants.PackageId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.SelectableCapabilityProviders, feature, SubagentConstants.PackageId);
        var parent = await runtime.CreateSessionAsync();
        var profile = runtime.CurrentProfile;
        runtime.ProfileService.SaveProfile(profile.ProfileId, profile.DisplayName, profile.Description, profile.Instructions,
            profile.ChatProviderId, profile.ChatModelId, profile.EmbeddingProviderId, profile.EmbeddingModelId,
            selectableCapabilityAssignments: [new(AgentProfileSelectableCapabilityKinds.Subagent, scout.SubagentId, SubagentConstants.PackageId)],
            behaviorLoopId: SubagentConstants.OrchestratedBehaviorLoopId);
        runtime.PermissionService.SetSessionUnrestrictedMode(parent, true);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var launch = await runtime.RunCoordinator.QueueUserMessageAsync(parent, profile.ProfileId, "Ask Scout to read the map.", runtime.CurrentWorkspaceId, timeout.Token);
        Assert.Equal(AgentRunStatus.Completed, launch.Status);
        var launchResult = Assert.Single(provider.Requests[1].Turns.SelectMany(turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "launch");
        Assert.False(launchResult.IsError, launchResult.TextContent);
        var match = System.Text.RegularExpressions.Regex.Match(launchResult.TextContent!, @"steer_run_id: ([\da-f-]{36})");
        Assert.True(Guid.TryParseExact(match.Groups[1].Value, "D", out steerRunId), launchResult.TextContent);
        var childRun = Assert.Single(runtime.Store.ListPreparingAdmissions(4));
        Assert.Equal(childRun.Key.RunId, steerRunId);
        var childExecution = runtime.Dispatcher.DispatchAndWaitAsync(steerRunId, timeout.Token);
        try
        {
            await childStarted.Task.WaitAsync(timeout.Token);
            var update = await runtime.RunCoordinator.QueueUserMessageAsync(parent, profile.ProfileId, "Update Scout.", runtime.CurrentWorkspaceId, timeout.Token);
            Assert.Equal(AgentRunStatus.Completed, update.Status);
            var steering = Assert.Single(runtime.Store.ListToolExecutions(parent), tool => tool.ToolId == "task");
            Assert.Equal(AgentToolExecutionStatus.Completed, steering.Status);
            Assert.Equal(AgentInputState.Pending, runtime.Store.GetInputReceipt(AgentLocalStore.ChildSteerCaller, steering.ExecutionId)!.State);
        }
        finally
        {
            releaseChild.TrySetResult();
            await childExecution;
        }
        Assert.Equal(6, provider.Requests.Count);
        Assert.Single(provider.Requests[5].Turns, turn => RenderTurnText(turn).Contains(followup, StringComparison.Ordinal));
        var child = Assert.Single(runtime.SessionService.ListSessions(), session => session.ParentSessionId == parent);
        Assert.Equal(childRun.Key, runtime.Store.GetLatestRun(child.SessionId)!.Key);
        Assert.Equal(AgentDurableRunStatus.Completed, runtime.Store.GetRun(steerRunId)!.Status);
        Assert.Single(runtime.SessionService.ListTurns(child.SessionId), turn => RenderTurnText(turn).Contains(followup, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("task", 1, true)]
    [InlineData("task", 0, false)]
    [InlineData("delegate_tasks", 1, false)]
    [InlineData("task", 1, false, true)]
    public async Task ChildRun_LostDelegationReply_RequiresAllReceiptsBeforeDispatch(string toolId, int receiptCount,
        bool canResume, bool damagedWorkspace = false)
    {
        var arguments = toolId == "task" ? "{}" : """{"tasks":[{},{}]}""";
        var provider = new ScriptedProvider((_, index) => index switch
        {
            1 => ToolRequest("delegation", toolId, arguments),
            2 => Complete("Child finished the recorded work."),
            3 => Complete("Director finished."),
            _ => throw new InvalidOperationException("A completed task was replayed."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var tool = new TestTool(toolId, isReadOnly: false, execute: context =>
        {
            var childProfile = runtime.CurrentProfile with
            {
                ProfileId = "qa",
                ModelBindings = null,
                SelectableCapabilityAssignments = [],
            };
            for (var slot = 0; slot < receiptCount; slot++)
            {
                var staged = runtime.Store.StageChildAdmission(new(context.SessionId!.Value, context.RunId!.Value,
                    context.RunRevision!.Value, context.ToolCallId!, runtime.CurrentWorkspaceId, null,
                    childProfile, "Inspect the saved work.", "QA"), slot);
                if (damagedWorkspace)
                    runtime.Store.UpdateSession(staged.Session with { WorkspaceId = runtime.WorkspaceService.CreateWorkspace("Other").WorkspaceId });
            }
            throw new SunderRpcException(new(SunderRpcErrorKind.DeadlineExceeded, "rpc.provider.deadline-exceeded",
                "The delegation reply was lost.", SunderRpcDispatchState.PossiblyDispatched, SunderRpcRetrySafety.Unsafe));
        });
        runtime.ExtensionCatalog.AddTool(tool, "younics.ai.agent.subagents");
        var parentId = await runtime.CreateSessionAsync(toolId);
        runtime.PermissionService.SetSessionUnrestrictedMode(parentId, true);
        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(parentId, runtime.CurrentProfileId,
            "Ask QA to inspect the existing work.", runtime.CurrentWorkspaceId);
        var delegation = Assert.Single(runtime.Store.ListToolExecutions(parentId));
        var history = runtime.Store.ReadRecordedDelegation(delegation.ExecutionId);
        Assert.Equal(damagedWorkspace ? 0 : receiptCount, history.Children.Count);
        if (damagedWorkspace) Assert.Empty(history.Description);
        Assert.Equal(1, tool.ExecutionCount);
        Assert.Single(provider.Requests);
        if (!canResume)
        {
            Assert.Equal(AgentRunStatus.Interrupted, checkpoint.Status);
            Assert.Contains("Delegation timed out", checkpoint.Summary);
            Assert.Equal(AgentToolExecutionStatus.Ambiguous, delegation.Status);
            Assert.Empty(runtime.Store.ListPreparingAdmissions(64));
            Assert.All(history.Children,
                child => Assert.Equal(AgentRunStatus.Interrupted, child.Status));
        }
        else
        {
            Assert.Equal(AgentDurableRunStatus.WaitingForChildren, runtime.Store.GetLatestRun(parentId)!.Status);
            Assert.Null(runtime.ActiveRunRegistry.GetCurrent(parentId, delegation.RunId, delegation.RunRevision));
            Assert.Single(runtime.Store.ListPreparingAdmissions(64));
            await runtime.Dispatcher.StartAsync();
            await WaitUntilAsync(() => runtime.Store.GetLatestRun(parentId)?.Status == AgentDurableRunStatus.Completed);
            Assert.Equal(1, tool.ExecutionCount);
            Assert.Equal(3, provider.Requests.Count);
            var result = Assert.Single(provider.Requests[2].Turns.SelectMany(turn => turn.Items),
                item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == delegation.CallId);
            Assert.Contains("Child finished the recorded work.", result.TextContent);
            Assert.Single(runtime.Store.ListToolExecutions(parentId));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentRunContinuation_UsesCoreSessionProjection_WhenChildCompletes(bool providerUnavailable)
    {
        const string toolId = "fetch_page";
        var provider = new ScriptedProvider(
            (request, requestIndex) =>
            {
                if (requestIndex == 1)
                {
                    return Complete("seeded parent context");
                }

                Assert.Equal(2, requestIndex);
                var systemInstructions = request.SystemInstructions ?? string.Empty;
                Assert.DoesNotContain("parent-old-000", systemInstructions, StringComparison.Ordinal);
                Assert.True(
                    request.Turns.Any(turn => turn.Role == AgentMessageRole.User
                                              && RenderTurnText(turn).Contains("Supplementary user-role context follows as JSON", StringComparison.Ordinal)
                                              && RenderTurnText(turn).Contains("parent-old-000", StringComparison.Ordinal)),
                    "The parent continuation request did not include projected supplementary context.");
                Assert.DoesNotContain(request.Turns, turn => RenderTurnText(turn) == "parent-old-000");
                Assert.True(
                    request.Turns.Any(turn => turn.Kind == AgentTurnKind.ToolResult
                                              && turn.Items.Any(item => item.CallId == "task-call")),
                    "The parent continuation request did not include the completed child tool result.");
                return Complete("parent resumed");
            }
        );
        provider.UsageHandler = (_, requestIndex) => requestIndex == 1
            ? Usage(totalTokens: 200_000)
            : Usage(totalTokens: 1_000);

        using var runtime = AgentTestRuntime.Create(provider, new TestTool(toolId));
        var parentSessionId = await runtime.CreateSessionAsync(toolId);
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        runtime.SessionService.UpdateSession(parentSession with { ProfileId = runtime.CurrentProfileId });
        for (var index = 0; index < 40; index++)
        {
            var role = index % 2 == 0 ? AgentMessageRole.User : AgentMessageRole.Assistant;
            runtime.SessionService.AppendTextTurn(parentSessionId, role, $"parent-old-{index:000}");
        }

        var seedCheckpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            parentSessionId,
            runtime.CurrentProfileId,
            "Prepare parent context.",
            runtime.CurrentWorkspaceId);
        Assert.Equal(AgentRunStatus.Completed, seedCheckpoint.Status);

        var parentUserTurn = runtime.SessionService.AppendTextTurn(
            parentSessionId,
            AgentMessageRole.User,
            "Parent task that delegated work.");
        var parentRun = runtime.SessionService.ReserveRun(
            parentSessionId,
            runtime.CurrentProfileId,
            "Parent task that delegated work.");
        var parentRunId = parentRun.Key.RunId;
        var parentRunRevision = parentRun.Key.RunRevision;
        runtime.SessionService.SaveCheckpoint(
            parentSessionId,
            parentRunRevision,
            AgentRunStatus.Running,
            "Parent running.");
        Assert.NotNull(runtime.Store.TryAppendToolCallTurn(parentRun.Key, runtime.Store.GetRun(parentRun.Key.RunId)!.Epoch,
            AgentMessageRole.Assistant, "task-call", "task", "{}"));
        var childSession = runtime.SessionService.CreateSession(
            "Child task",
            parentSessionId: parentSessionId,
            rootSessionId: parentSessionId,
            parentRunId: parentRunId,
            parentRunRevision: parentRunRevision,
            parentToolCallId: "task-call",
            profileId: runtime.CurrentProfileId);
        Assert.NotNull(runtime.SessionService.SuspendRun(
            parentRun.Key,
            new AgentChildJoinRunSuspension(
                parentUserTurn.TurnId,
                "task",
                "{}",
                [new AgentChildJoinTask(childSession.SessionId, "task-call", childSession.Title)],
                []),
            "Waiting for child."));
        runtime.SessionService.UpdateSession(
            runtime.SessionService.GetSession(parentSessionId)! with { ProfileId = "mutable-session-profile" });
        runtime.SessionService.AppendTextTurn(childSession.SessionId, AgentMessageRole.Assistant, "Child task result.");
        var childCheckpoint = runtime.SessionService.SaveCheckpoint(childSession.SessionId, 1, AgentRunStatus.Completed, "Child completed.");

        // An approval callback can outlive the link and checkpoint it captured.
        var storedChild = runtime.SessionService.GetSession(childSession.SessionId)!;
        runtime.Store.UpdateSession(storedChild with { ParentToolCallId = "later-call" });
        Assert.Null(await runtime.ParentRunContinuationService.TryResumeAfterChildCompletionAsync(
            childSession, childCheckpoint, runtime.CurrentWorkspaceId, CancellationToken.None));
        runtime.Store.UpdateSession(storedChild);
        Assert.Null(await runtime.ParentRunContinuationService.TryResumeAfterChildCompletionAsync(
            childSession, childCheckpoint with { CheckpointId = Guid.NewGuid() }, runtime.CurrentWorkspaceId, CancellationToken.None));
        Assert.Equal(AgentDurableRunStatus.WaitingForApproval, runtime.Store.GetRun(parentRunId)!.Status);
        Assert.Single(provider.Requests);

        if (providerUnavailable) provider.DescriptorFailure = SunderRpcErrorKind.StaleEndpoint;
        var resumedCheckpoint = await runtime.ParentRunContinuationService.TryResumeAfterChildCompletionAsync(
            childSession,
            childCheckpoint,
            runtime.CurrentWorkspaceId,
            CancellationToken.None);

        Assert.NotNull(resumedCheckpoint);
        Assert.Empty(runtime.Store.ListDispatchableParentContinuationWork());
        Assert.Contains(runtime.SessionService.ListTurns(parentSessionId), turn => turn.TurnId == parentUserTurn.TurnId);
        Assert.Equal(providerUnavailable ? 1 : 2, provider.Requests.Count);
        if (providerUnavailable)
        {
            Assert.Equal(AgentRunStatus.Failed, resumedCheckpoint.Status);
            Assert.Contains("could not be reached", resumedCheckpoint.Summary);
        }
        else
        {
            Assert.True(resumedCheckpoint.Status == AgentRunStatus.Completed, resumedCheckpoint.Summary);
        }
    }

    [Fact]
    public async Task ParentRunContinuation_ConcurrentChildrenConsumeOneFinalDurableWorkItem()
    {
        var provider = new ScriptedProvider((_, requestIndex) =>
            requestIndex == 1
                ? Complete("parent resumed once")
                : throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."));
        using var runtime = AgentTestRuntime.Create(provider);
        var parentSessionId = await runtime.CreateSessionAsync("noop");
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        runtime.SessionService.UpdateSession(parentSession with { ProfileId = runtime.CurrentProfileId });
        var userTurn = runtime.SessionService.AppendTextTurn(
            parentSessionId,
            AgentMessageRole.User,
            "Delegate two tasks.");
        var run = runtime.SessionService.ReserveRun(
            parentSessionId,
            runtime.CurrentProfileId,
            "Delegate two tasks.");
        var running = Assert.IsType<AgentRunTransitionResult>(runtime.Store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Parent running."));
        runtime.SessionService.AppendToolCallTurn(
            parentSessionId,
            AgentMessageRole.Assistant,
            "task-call",
            "delegate_tasks",
            "{}");
        var firstChild = runtime.SessionService.CreateSession(
            "First child",
            parentSessionId: parentSessionId,
            rootSessionId: parentSessionId,
            parentRunId: run.Key.RunId,
            parentRunRevision: run.Key.RunRevision,
            parentToolCallId: "task-call",
            profileId: runtime.CurrentProfileId);
        var secondChild = runtime.SessionService.CreateSession(
            "Second child",
            parentSessionId: parentSessionId,
            rootSessionId: parentSessionId,
            parentRunId: run.Key.RunId,
            parentRunRevision: run.Key.RunRevision,
            parentToolCallId: "task-call",
            profileId: runtime.CurrentProfileId);
        Assert.NotNull(runtime.Store.SuspendRun(
            run.Key,
            running.Run.Epoch,
            new AgentChildJoinRunSuspension(
                userTurn.TurnId,
                "delegate_tasks",
                "{}",
                [
                    new AgentChildJoinTask(firstChild.SessionId, "task-call", firstChild.Title),
                    new AgentChildJoinTask(secondChild.SessionId, "task-call", secondChild.Title),
                ],
                []),
            "Waiting for children."));
        runtime.SessionService.AppendTextTurn(firstChild.SessionId, AgentMessageRole.Assistant, "First result.");
        runtime.SessionService.AppendTextTurn(secondChild.SessionId, AgentMessageRole.Assistant, "Second result.");
        var firstCheckpoint = runtime.SessionService.SaveCheckpoint(
            firstChild.SessionId,
            1,
            AgentRunStatus.Completed,
            "First completed.");
        var secondCheckpoint = runtime.SessionService.SaveCheckpoint(
            secondChild.SessionId,
            1,
            AgentRunStatus.Completed,
            "Second completed.");
        var unwindingHandle = new AgentActiveRunHandle(
            run.Key.RunId,
            run.Key.RunRevision,
            run.StartedAtUtc,
            run.ProfileId,
            run.UserMessage,
            new CancellationTokenSource());
        Assert.True(runtime.ActiveRunRegistry.Activate(parentSessionId, unwindingHandle).IsAccepted);

        await Task.WhenAll(
            runtime.ParentRunContinuationService.TryResumeAfterChildCompletionAsync(
                firstChild,
                firstCheckpoint,
                runtime.CurrentWorkspaceId,
                CancellationToken.None),
            runtime.ParentRunContinuationService.TryResumeAfterChildCompletionAsync(
                secondChild,
                secondCheckpoint,
                runtime.CurrentWorkspaceId,
                CancellationToken.None));

        Assert.Empty(provider.Requests);
        runtime.ActiveRunRegistry.Complete(
            parentSessionId,
            run.Key.RunId,
            run.Key.RunRevision);
        unwindingHandle.CancellationTokenSource.Dispose();
        await WaitUntilAsync(() => provider.Requests.Count == 1
            && runtime.Store.GetRun(run.Key.RunId)?.Status == AgentDurableRunStatus.Completed);

        Assert.Single(provider.Requests);
        Assert.Equal(AgentDurableRunStatus.Completed, runtime.Store.GetRun(run.Key.RunId)?.Status);
        Assert.Single(
            runtime.SessionService.ListTurns(parentSessionId)
                .SelectMany(turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "task-call");
        Assert.Empty(runtime.Store.ListDispatchableParentContinuationWork());
    }

    [Fact]
    public async Task ParentRunContinuation_CancellationAfterExecutionStartsInterruptsDurableRun()
    {
        var executionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            executionStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        var provider = new ScriptedProvider(
            (_, _) => Complete("must not complete"),
            beforeExecutionHandler: WaitForCancellationAsync);
        using var runtime = AgentTestRuntime.Create(provider);
        var parentSessionId = await runtime.CreateSessionAsync("noop");
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        runtime.SessionService.UpdateSession(parentSession with { ProfileId = runtime.CurrentProfileId });
        var userTurn = runtime.SessionService.AppendTextTurn(
            parentSessionId,
            AgentMessageRole.User,
            "Delegate one task.");
        var run = runtime.SessionService.ReserveRun(
            parentSessionId,
            runtime.CurrentProfileId,
            "Delegate one task.");
        var running = Assert.IsType<AgentRunTransitionResult>(runtime.Store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Parent running."));
        runtime.SessionService.AppendToolCallTurn(
            parentSessionId,
            AgentMessageRole.Assistant,
            "task-call",
            "task",
            "{}");
        var child = runtime.SessionService.CreateSession(
            "Child",
            parentSessionId: parentSessionId,
            rootSessionId: parentSessionId,
            parentRunId: run.Key.RunId,
            parentRunRevision: run.Key.RunRevision,
            parentToolCallId: "task-call",
            profileId: runtime.CurrentProfileId);
        Assert.NotNull(runtime.Store.SuspendRun(
            run.Key,
            running.Run.Epoch,
            new AgentChildJoinRunSuspension(
                userTurn.TurnId,
                "task",
                "{}",
                [new AgentChildJoinTask(child.SessionId, "task-call", child.Title)],
                []),
            "Waiting for child."));
        runtime.SessionService.AppendTextTurn(child.SessionId, AgentMessageRole.Assistant, "Child result.");
        var childCheckpoint = runtime.SessionService.SaveCheckpoint(
            child.SessionId,
            1,
            AgentRunStatus.Completed,
            "Child completed.");

        var continuation = runtime.ParentRunContinuationService.TryResumeAfterChildCompletionAsync(
            child,
            childCheckpoint,
            runtime.CurrentWorkspaceId,
            CancellationToken.None);
        await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var active = runtime.ActiveRunRegistry.GetCurrent(
            parentSessionId,
            run.Key.RunId,
            run.Key.RunRevision);
        Assert.NotNull(active);
        Assert.Equal(run.StartedAtUtc, active!.StartedAtUtc);
        active.CancellationTokenSource.Cancel();

        var checkpoint = await continuation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AgentRunStatus.Interrupted, checkpoint?.Status);
        Assert.Equal(AgentDurableRunStatus.Interrupted, runtime.Store.GetRun(run.Key.RunId)?.Status);
        Assert.Empty(runtime.Store.ListDispatchableParentContinuationWork());
    }

    [Fact]
    public async Task ParentRunContinuation_StaleReadyWorkIsInterruptedWithoutTranscriptMutation()
    {
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("must not execute")));
        var parentSessionId = await runtime.CreateSessionAsync("noop");
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        runtime.SessionService.UpdateSession(parentSession with { ProfileId = runtime.CurrentProfileId });
        var userTurn = runtime.SessionService.AppendTextTurn(
            parentSessionId,
            AgentMessageRole.User,
            "Delegate stale task.");
        var run = runtime.SessionService.ReserveRun(
            parentSessionId,
            runtime.CurrentProfileId,
            "Delegate stale task.");
        var running = Assert.IsType<AgentRunTransitionResult>(runtime.Store.TryTransitionRun(
            run.Key,
            run.Epoch,
            AgentRunStatus.Running,
            "Parent running."));
        runtime.SessionService.AppendToolCallTurn(
            parentSessionId,
            AgentMessageRole.Assistant,
            "task-call",
            "task",
            "{}");
        var child = runtime.SessionService.CreateSession(
            "Child",
            parentSessionId: parentSessionId,
            rootSessionId: parentSessionId,
            parentRunId: run.Key.RunId,
            parentRunRevision: run.Key.RunRevision,
            parentToolCallId: "task-call",
            profileId: runtime.CurrentProfileId);
        var suspended = Assert.IsType<AgentRunSuspensionResult>(runtime.Store.SuspendRun(
            run.Key,
            running.Run.Epoch,
            new AgentChildJoinRunSuspension(
                userTurn.TurnId,
                "task",
                "{}",
                [new AgentChildJoinTask(child.SessionId, "task-call", child.Title)],
                []),
            "Waiting for child."));
        var checkpoint = runtime.Store.SaveCheckpoint(child.SessionId, 1, AgentRunStatus.Completed, "Child result.");
        var ready = runtime.Store.CompleteChildJoinTask(
            run.Key, runtime.Store.GetRun(run.Key.RunId)!.Epoch, suspended.ContinuationToken,
            new(child.SessionId, "task-call"), (runtime.CurrentWorkspaceId, checkpoint));
        Assert.True(ready.IsReady);
        _ = runtime.SessionService.ReserveRun(
            parentSessionId,
            runtime.CurrentProfileId,
            "Newer message.");

        await runtime.ParentRunContinuationService.ProcessPendingWorkAsync(CancellationToken.None);

        Assert.Equal(AgentDurableRunStatus.Interrupted, runtime.Store.GetRun(run.Key.RunId)?.Status);
        Assert.DoesNotContain(
            runtime.SessionService.ListTurns(parentSessionId).SelectMany(turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "task-call");
        Assert.Empty(runtime.Store.ListDispatchableParentContinuationWork());
    }

    [Fact]
    public async Task ChildRunResult_RejectsCheckpointFromDifferentSession()
    {
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("unused")));
        var parentSessionId = await runtime.CreateSessionAsync("noop");
        var child = runtime.SessionService.CreateSession(
            "Child",
            parentSessionId: parentSessionId,
            rootSessionId: parentSessionId,
            profileId: runtime.CurrentProfileId);
        var foreignCheckpoint = new AgentRunCheckpointRecord(
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            AgentRunStatus.Completed,
            "Foreign checkpoint.",
            DateTimeOffset.UtcNow);
        var childSessions = new AgentChildRunSessionService(
            runtime.SessionService,
            runtime.ProfileService);

        Assert.Throws<InvalidOperationException>(() =>
            childSessions.BuildResult(child, foreignCheckpoint));
        Assert.Null(await runtime.ParentRunContinuationService.TryResumeAfterChildCompletionAsync(
            child,
            foreignCheckpoint,
            runtime.CurrentWorkspaceId,
            CancellationToken.None));
    }

    [Fact]
    public async Task PermissionEvaluation_InheritsUnrestrictedModeFromParentSession()
    {
        const string toolId = "approval_tool";

        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done"))
        );
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(
            RegressionTestBindings.PermissionSurfaces,
            toolSource
        );
        var parentSessionId = await runtime.CreateSessionAsync(toolId);
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        var childSession = runtime.SessionService.CreateSession(
            "Child Session",
            parentSessionId: parentSessionId,
            rootSessionId: parentSession.RootSessionId ?? parentSession.SessionId,
            profileId: runtime.CurrentProfileId,
            agentKind: "subagent"
        );
        runtime.PermissionService.SetSessionUnrestrictedMode(parentSessionId, true);

        var evaluation = await runtime.PermissionService.EvaluateAsync(
            childSession.SessionId,
            new AgentPermissionRequest(
                PermissionedToolSource.ActionIdForTests,
                PermissionedToolSource.BoundaryIdForTests,
                "Execute approval tool"
            )
        );

        Assert.Equal(AgentPermissionDecision.Allow, evaluation.Decision);
        Assert.Equal(AgentPermissionDecision.Ask, evaluation.BaseDecision);
        Assert.Equal(AgentPermissionDecisionSource.UnrestrictedMode, evaluation.Source);
        Assert.Equal(parentSessionId, evaluation.SourceSessionId);
        Assert.Contains("inherited Unrestricted Mode", evaluation.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SubagentService_SaveSubagent_RequiresDescription()
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-description-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var subagent = service.CreateSubagent("Researcher");

            Assert.False(subagent.HasRequiredDescription);
            var ex = Assert.Throws<SubagentOwnerOperationException>(
                () =>
                    SaveSubagent(service,
                        subagent.SubagentId,
                        subagent.DisplayName,
                        " ",
                        subagent.Instructions,
                        null,
                        null,
                        []
                    )
            );
            Assert.Contains(
                "description is required",
                ex.Message,
                StringComparison.OrdinalIgnoreCase
            );
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public void SubagentService_SaveSubagent_ClearsModelSettingsWhenProviderInherits()
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-model-inherit-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var subagent = service.CreateSubagent("Researcher");

            var saved = SaveSubagent(service,
                subagent.SubagentId,
                subagent.DisplayName,
                "Investigates delegated research tasks.",
                subagent.Instructions,
                null,
                "stale-model",
                [],
                "{\"reasoningVariantId\":\"high\"}"
            );

            Assert.Null(saved.ChatProviderId);
            Assert.Null(saved.ChatModelId);
            Assert.Null(saved.ChatModelSettingsJson);
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public async Task SubagentFeature_ListCapabilitiesAsync_MarksIncompleteSubagentsUnavailable()
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-capability-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var incomplete = service.CreateSubagent("Incomplete");
            var usable = service.CreateSubagent("Researcher");
            SaveSubagent(service,
                usable.SubagentId,
                usable.DisplayName,
                "Investigates delegated research tasks.",
                usable.Instructions,
                null,
                null,
                []
            );
            using var extensionCatalog = new TestExtensionCatalog();
            AddSubagentBehaviorLoop(extensionCatalog);
            var feature = extensionCatalog.CreateSubagentFeature(service);
            using var featureProbe = new GeneratedToolSourceProbe(
                extensionCatalog, feature, SubagentConstants.PackageId, withSelectableCapabilities: true);

            var capabilities = await featureProbe.ListCapabilitiesAsync(
                new AgentProfileSelectableCapabilityRequest(
                    CreateBehaviorLoopProfile(SubagentConstants.OrchestratedBehaviorLoopId)
                )
            );

            Assert.Contains(
                capabilities,
                capability =>
                    capability.CapabilityId == usable.SubagentId && capability.IsSelectable
            );
            var incompleteCapability = Assert.Single(
                capabilities,
                capability => capability.CapabilityId == incomplete.SubagentId
            );
            Assert.False(incompleteCapability.IsSelectable);
            Assert.Contains(
                "Add a description to enable this subagent.",
                incompleteCapability.StatusText,
                StringComparison.OrdinalIgnoreCase
            );
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public async Task SubagentFeature_ListCapabilitiesAsync_HidesSubagents_WhenBehaviorLoopDoesNotSupportSubagents()
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-capability-gating-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var subagent = service.CreateSubagent("Researcher");
            SaveSubagent(service,
                subagent.SubagentId,
                subagent.DisplayName,
                "Investigates delegated research tasks.",
                subagent.Instructions,
                null,
                null,
                []
            );
            var extensionCatalog = new TestExtensionCatalog();
            extensionCatalog.AddBehaviorLoop(new TestBehaviorLoop(AgentBehaviorLoopIds.Default, "Default")
            );
            extensionCatalog.AddBehaviorLoop(new TestBehaviorLoop("feature-loop", "Feature Loop", [SubagentConstants.FeatureKind])
            );
            var feature = extensionCatalog.CreateSubagentFeature(service);
            using var featureProbe = new GeneratedToolSourceProbe(
                extensionCatalog, feature, SubagentConstants.PackageId, withSelectableCapabilities: true);

            var defaultCapabilities = await featureProbe.ListCapabilitiesAsync(
                new AgentProfileSelectableCapabilityRequest(
                    CreateBehaviorLoopProfile(AgentBehaviorLoopIds.Default)
                )
            );
            var featureCapabilities = await featureProbe.ListCapabilitiesAsync(
                new AgentProfileSelectableCapabilityRequest(CreateBehaviorLoopProfile("feature-loop"))
            );

            Assert.Empty(defaultCapabilities);
            Assert.Contains(featureCapabilities, capability => capability.CapabilityId == subagent.SubagentId);
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public async Task SubagentFeature_ListToolsAsync_RendersDescriptionDrivenGuidance()
    {
        var now = DateTimeOffset.UtcNow;
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-tool-description-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var subagent = service.CreateSubagent("Researcher");
            SaveSubagent(service,
                subagent.SubagentId,
                subagent.DisplayName,
                "Investigates delegated research tasks and reports concise findings.",
                subagent.Instructions,
                null,
                null,
                []
            );
            var profile = new AgentProfileRecord(
                "profile-1",
                "Parent",
                null,
                null,
                "provider",
                "model",
                null,
                null,
                now,
                now,
                [],
                [
                    new AgentProfileSelectableCapabilityAssignmentRecord(
                        AgentProfileSelectableCapabilityKinds.Subagent,
                        subagent.SubagentId,
                        SubagentConstants.PackageId
                    ),
                ],
                SubagentConstants.OrchestratedBehaviorLoopId
            );
            using var extensionCatalog = new TestExtensionCatalog();
            AddSubagentBehaviorLoop(extensionCatalog);
            var feature = extensionCatalog.CreateSubagentFeature(service);
            using var featureProbe = new GeneratedToolSourceProbe(
                extensionCatalog, feature, SubagentConstants.PackageId);

            var tools = await featureProbe.ListToolsAsync(
                new AgentToolSourceContext(
                    SessionId: null,
                    profile,
                    Workspace: null,
                    ExecutionBinding: null
                )
            );

            var taskTool = Assert.Single(
                tools,
                tool => tool.ToolId == SubagentConstants.TaskToolId
            );
            Assert.Contains(
                "matches one or more enabled subagent descriptions",
                taskTool.Description,
                StringComparison.Ordinal
            );
            Assert.Contains(
                "Investigates delegated research tasks",
                taskTool.Description,
                StringComparison.Ordinal
            );
            Assert.Contains(
                "Do not invent subagent purposes",
                taskTool.RuntimeInstructions,
                StringComparison.Ordinal
            );
            Assert.DoesNotContain(
                "codebase",
                taskTool.Description,
                StringComparison.OrdinalIgnoreCase
            );
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public async Task SubagentTaskTool_ReturnsConfigurationError_WhenSelectedSubagentIsIncomplete()
    {
        var now = DateTimeOffset.UtcNow;
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-incomplete-task-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var subagent = service.CreateSubagent("Researcher");
            var profile = new AgentProfileRecord(
                "profile-1",
                "Parent",
                null,
                null,
                "provider",
                "model",
                null,
                null,
                now,
                now,
                [],
                [
                    new AgentProfileSelectableCapabilityAssignmentRecord(
                        AgentProfileSelectableCapabilityKinds.Subagent,
                        subagent.SubagentId,
                        SubagentConstants.PackageId
                    ),
                ],
                SubagentConstants.OrchestratedBehaviorLoopId
            );
            var session = new AgentSessionRecord(
                Guid.NewGuid(),
                "Parent Session",
                AgentSessionState.Active,
                now,
                now,
                ProfileId: profile.ProfileId,
                BehaviorLoopId: profile.BehaviorLoopId
            );
            var workspace = new AgentWorkspaceRecord("workspace", "Workspace", null, now, now);
            using var extensionCatalog = new TestExtensionCatalog();
            AddSubagentBehaviorLoop(extensionCatalog);
            extensionCatalog.AddRuntimeCatalog(
                new TestRuntimeCatalog([profile], [session], [workspace])
            );
            extensionCatalog.AddChildRunExecutor(
                new CapturingChildRunExecutor()
            );
            var feature = extensionCatalog.CreateSubagentFeature(service);
            using var featureProbe = new GeneratedToolSourceProbe(
                extensionCatalog, feature, SubagentConstants.PackageId);

            var result = await featureProbe.ExecuteAsync(
                new AgentToolExecutionContext(
                    session.SessionId,
                    profile.ProfileId,
                    workspace,
                    RunId: Guid.NewGuid(),
                    RunRevision: 1,
                    UserTurnId: Guid.NewGuid(),
                    ToolCallId: "task-call"
                ),
                new AgentToolRequest(
                    SubagentConstants.TaskToolId,
                    $"{{\"description\":\"Research\",\"prompt\":\"Do research\",\"subagent_type\":\"{subagent.SubagentId}\"}}"
                )
            );

            Assert.True(result.IsError);
            Assert.Equal("subagent-description-required", result.ErrorCode);
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public async Task QueueUserMessageAsync_ContinuesProviderAfterFailedSubagentResult()
    {
        const string toolId = "failing_subagent";
        var provider = new ScriptedProvider(
            (request, requestIndex) =>
                requestIndex switch
                {
                    1 => ToolRequest("call-1", toolId, "{}"),
                    2 => AssertErroredToolResultAndComplete(
                        request,
                        toolId,
                        "call-1",
                        AgentToolResultErrorCodes.SubagentRunFailed,
                        "subagent failed"
                    ),
                    _ => throw new Xunit.Sdk.XunitException(
                        $"Unexpected provider request {requestIndex}."
                    ),
                }
        );
        var tool = new GenericErrorResultTool(
            toolId,
            AgentToolResultErrorCodes.SubagentRunFailed,
            "subagent failed"
        );
        using var runtime = AgentTestRuntime.Create(provider, tool);
        var sessionId = await runtime.CreateSessionAsync(toolId);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the failing subagent tool.",
            runtime.CurrentWorkspaceId
        );

        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(1, tool.ExecutionCount);
    }

    [Fact]
    public async Task SubagentTaskTool_UsesSubagentCapabilitySelection()
    {
        const string toolId = "fetch_page";
        var now = DateTimeOffset.UtcNow;
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-tests",
            Guid.NewGuid().ToString("N")
        );
        var store = new SubagentStore(new TestPackageContext(rootPath));
        var service = new SubagentService(store);
        var subagent = service.CreateSubagent("Researcher");
        SaveSubagent(service,
            subagent.SubagentId,
            subagent.DisplayName,
            "Research specialist",
            "Research things.",
            "override-provider",
            "override-model",
            [
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Tool,
                    toolId
                ),
            ]
        );
        var profile = new AgentProfileRecord(
            "profile-1",
            "Parent",
            null,
            null,
            "provider",
            "model",
            null,
            null,
            now,
            now,
            [
                new AgentProfileModelBindingRecord(
                    "profile-1",
                    AgentModelCapabilityKinds.Chat,
                    "provider",
                    "model",
                    null,
                    now
                ),
            ],
            [
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Subagent,
                    subagent.SubagentId,
                    SubagentConstants.PackageId
                ),
            ],
            SubagentConstants.OrchestratedBehaviorLoopId
        );
        var session = new AgentSessionRecord(
            Guid.NewGuid(),
            "Parent Session",
            AgentSessionState.Active,
            now,
            now,
            ProfileId: profile.ProfileId,
            BehaviorLoopId: profile.BehaviorLoopId
        );
        var workspace = new AgentWorkspaceRecord("workspace", "Workspace", null, now, now);
        var childExecutor = new CapturingChildRunExecutor();
        var runtimeCatalog = new TestRuntimeCatalog([profile], [session], [workspace]);
        using var extensionCatalog = new TestExtensionCatalog();
        AddSubagentBehaviorLoop(extensionCatalog);
        extensionCatalog.AddRuntimeCatalog(runtimeCatalog);
        extensionCatalog.AddChildRunExecutor(childExecutor);
        var feature = extensionCatalog.CreateSubagentFeature(service);
        using var featureProbe = new GeneratedToolSourceProbe(
            extensionCatalog, feature, SubagentConstants.PackageId);

        var result = await featureProbe.ExecuteAsync(
            new AgentToolExecutionContext(
                session.SessionId,
                profile.ProfileId,
                workspace,
                RunId: Guid.NewGuid(),
                RunRevision: 1,
                UserTurnId: Guid.NewGuid(),
                ToolCallId: "task-call"
            ),
            new AgentToolRequest(
                SubagentConstants.TaskToolId,
                $"{{\"description\":\"Research\",\"prompt\":\"Do research\",\"subagent_type\":\"{subagent.SubagentId}\"}}"
            )
        );

        Assert.False(result.IsError);
        Assert.NotNull(childExecutor.Request);
        Assert.Equal("override-provider", childExecutor.Request!.ChildProfile.ChatProviderId);
        Assert.Equal("override-model", childExecutor.Request.ChildProfile.ChatModelId);
        Assert.Contains(
            childExecutor.Request.ChildProfile.ModelBindings ?? [],
            binding =>
                binding.CapabilityKind == AgentModelCapabilityKinds.Chat
                && binding.ProviderId == "override-provider"
                && binding.ModelId == "override-model"
        );
        Assert.Contains(
            childExecutor.Request!.ChildProfile.SelectableCapabilityAssignments ?? [],
            assignment =>
                assignment.Kind == AgentProfileSelectableCapabilityKinds.Tool
                && assignment.CapabilityId == toolId
        );
        Assert.False(string.IsNullOrWhiteSpace(result.StructuredPayloadJson));
        using var payloadDocument = JsonDocument.Parse(result.StructuredPayloadJson!);
        Assert.Equal(
            "Researcher",
            payloadDocument.RootElement.GetProperty("subagentName").GetString()
        );
        Assert.Equal(
            "Research",
            payloadDocument.RootElement.GetProperty("childSessionTitle").GetString()
        );
        Assert.Equal(
            result.BackendId,
            Guid.Parse(payloadDocument.RootElement.GetProperty("childSessionId").GetString()!)
                .ToString("N")
        );
    }

    [Fact]
    public async Task SubagentTaskTool_InheritsParentChatModelSettings_WhenNoOverrideIsConfigured()
    {
        var now = DateTimeOffset.UtcNow;
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-inherit-settings-tests",
            Guid.NewGuid().ToString("N")
        );
        var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
        var subagent = service.CreateSubagent("Researcher");
        SaveSubagent(service,
            subagent.SubagentId,
            subagent.DisplayName,
            "Research specialist",
            "Research things.",
            null,
            null,
            []
        );
        const string parentSettingsJson = "{\"reasoningVariantId\":\"high\"}";
        var profile = new AgentProfileRecord(
            "profile-1",
            "Parent",
            null,
            null,
            "provider",
            "model",
            null,
            null,
            now,
            now,
            [
                new AgentProfileModelBindingRecord(
                    "profile-1",
                    AgentModelCapabilityKinds.Chat,
                    "provider",
                    "model",
                    parentSettingsJson,
                    now
                ),
            ],
            [
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Subagent,
                    subagent.SubagentId,
                    SubagentConstants.PackageId
                ),
            ],
            SubagentConstants.OrchestratedBehaviorLoopId
        );
        var session = new AgentSessionRecord(
            Guid.NewGuid(),
            "Parent Session",
            AgentSessionState.Active,
            now,
            now,
            ProfileId: profile.ProfileId,
            BehaviorLoopId: profile.BehaviorLoopId
        );
        var workspace = new AgentWorkspaceRecord("workspace", "Workspace", null, now, now);
        var childExecutor = new CapturingChildRunExecutor();
        using var extensionCatalog = new TestExtensionCatalog();
        AddSubagentBehaviorLoop(extensionCatalog);
        extensionCatalog.AddRuntimeCatalog(
            new TestRuntimeCatalog([profile], [session], [workspace])
        );
        extensionCatalog.AddChildRunExecutor(childExecutor);
        var feature = extensionCatalog.CreateSubagentFeature(service);
        using var featureProbe = new GeneratedToolSourceProbe(
            extensionCatalog, feature, SubagentConstants.PackageId);

        var result = await featureProbe.ExecuteAsync(
            new AgentToolExecutionContext(
                session.SessionId,
                profile.ProfileId,
                workspace,
                RunId: Guid.NewGuid(),
                RunRevision: 1,
                UserTurnId: Guid.NewGuid(),
                ToolCallId: "task-call"
            ),
            new AgentToolRequest(
                SubagentConstants.TaskToolId,
                $"{{\"description\":\"Research\",\"prompt\":\"Do research\",\"subagent_type\":\"{subagent.SubagentId}\"}}"
            )
        );

        Assert.False(result.IsError);
        var chatBinding = Assert.Single(
            childExecutor.Request!.ChildProfile.ModelBindings!,
            binding => binding.CapabilityKind == AgentModelCapabilityKinds.Chat
        );
        Assert.Equal(parentSettingsJson, chatBinding.SettingsJson);
    }

    [Fact]
    public async Task SubagentTaskTool_UsesOverrideChatModelSettings_WhenOverrideIsConfigured()
    {
        var now = DateTimeOffset.UtcNow;
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-override-settings-tests",
            Guid.NewGuid().ToString("N")
        );
        var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
        var subagent = service.CreateSubagent("Researcher");
        const string overrideSettingsJson = "{\"reasoningVariantId\":\"low\"}";
        SaveSubagent(service,
            subagent.SubagentId,
            subagent.DisplayName,
            "Research specialist",
            "Research things.",
            "override-provider",
            "override-model",
            [],
            overrideSettingsJson
        );
        var profile = new AgentProfileRecord(
            "profile-1",
            "Parent",
            null,
            null,
            "provider",
            "model",
            null,
            null,
            now,
            now,
            [
                new AgentProfileModelBindingRecord(
                    "profile-1",
                    AgentModelCapabilityKinds.Chat,
                    "provider",
                    "model",
                    "{\"reasoningVariantId\":\"high\"}",
                    now
                ),
            ],
            [
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Subagent,
                    subagent.SubagentId,
                    SubagentConstants.PackageId
                ),
            ],
            SubagentConstants.OrchestratedBehaviorLoopId
        );
        var session = new AgentSessionRecord(
            Guid.NewGuid(),
            "Parent Session",
            AgentSessionState.Active,
            now,
            now,
            ProfileId: profile.ProfileId,
            BehaviorLoopId: profile.BehaviorLoopId
        );
        var workspace = new AgentWorkspaceRecord("workspace", "Workspace", null, now, now);
        var childExecutor = new CapturingChildRunExecutor();
        using var extensionCatalog = new TestExtensionCatalog();
        AddSubagentBehaviorLoop(extensionCatalog);
        extensionCatalog.AddRuntimeCatalog(
            new TestRuntimeCatalog([profile], [session], [workspace])
        );
        extensionCatalog.AddChildRunExecutor(childExecutor);
        var feature = extensionCatalog.CreateSubagentFeature(service);
        using var featureProbe = new GeneratedToolSourceProbe(
            extensionCatalog, feature, SubagentConstants.PackageId);

        var result = await featureProbe.ExecuteAsync(
            new AgentToolExecutionContext(
                session.SessionId,
                profile.ProfileId,
                workspace,
                RunId: Guid.NewGuid(),
                RunRevision: 1,
                UserTurnId: Guid.NewGuid(),
                ToolCallId: "task-call"
            ),
            new AgentToolRequest(
                SubagentConstants.TaskToolId,
                $"{{\"description\":\"Research\",\"prompt\":\"Do research\",\"subagent_type\":\"{subagent.SubagentId}\"}}"
            )
        );

        Assert.False(result.IsError);
        var chatBinding = Assert.Single(
            childExecutor.Request!.ChildProfile.ModelBindings!,
            binding => binding.CapabilityKind == AgentModelCapabilityKinds.Chat
        );
        Assert.Equal("override-provider", chatBinding.ProviderId);
        Assert.Equal("override-model", chatBinding.ModelId);
        Assert.Equal(overrideSettingsJson, chatBinding.SettingsJson);
    }

    [Fact]
    public async Task SubagentDelegateTasksTool_RunsReadOnlySubagentsConcurrently()
    {
        var now = DateTimeOffset.UtcNow;
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-batch-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var first = service.CreateSubagent("Researcher");
            SaveSubagent(service,
                first.SubagentId,
                first.DisplayName,
                "Investigates delegated research tasks.",
                first.Instructions,
                null,
                null,
                []
            );
            var second = service.CreateSubagent("Reviewer");
            SaveSubagent(service,
                second.SubagentId,
                second.DisplayName,
                "Reviews delegated findings for risks.",
                second.Instructions,
                null,
                null,
                []
            );
            var profile = new AgentProfileRecord(
                "profile-1",
                "Parent",
                null,
                null,
                "provider",
                "model",
                null,
                null,
                now,
                now,
                [],
                [
                    new AgentProfileSelectableCapabilityAssignmentRecord(
                        AgentProfileSelectableCapabilityKinds.Subagent,
                        first.SubagentId,
                        SubagentConstants.PackageId
                    ),
                    new AgentProfileSelectableCapabilityAssignmentRecord(
                        AgentProfileSelectableCapabilityKinds.Subagent,
                        second.SubagentId,
                        SubagentConstants.PackageId
                    ),
                ],
                SubagentConstants.OrchestratedBehaviorLoopId
            );
            var session = new AgentSessionRecord(
                Guid.NewGuid(),
                "Parent Session",
                AgentSessionState.Active,
                now,
                now,
                ProfileId: profile.ProfileId,
                BehaviorLoopId: profile.BehaviorLoopId
            );
            var workspace = new AgentWorkspaceRecord("workspace", "Workspace", null, now, now);
            var childExecutor = new CapturingChildRunExecutor();
            using var extensionCatalog = new TestExtensionCatalog();
            AddSubagentBehaviorLoop(extensionCatalog);
            extensionCatalog.AddRuntimeCatalog(
                new TestRuntimeCatalog([profile], [session], [workspace])
            );
            extensionCatalog.AddChildRunExecutor(childExecutor);
            var feature = extensionCatalog.CreateSubagentFeature(service);
            using var featureProbe = new GeneratedToolSourceProbe(
                extensionCatalog, feature, SubagentConstants.PackageId);
            var argumentsJson = JsonSerializer.Serialize(
                new
                {
                    tasks = new[]
                    {
                        new
                        {
                            description = "Research",
                            prompt = "Research the target.",
                            subagent_type = first.SubagentId,
                        },
                        new
                        {
                            description = "Review",
                            prompt = "Review the findings.",
                            subagent_type = second.SubagentId,
                        },
                    },
                }
            );

            var result = await featureProbe.ExecuteAsync(
                new AgentToolExecutionContext(
                    session.SessionId,
                    profile.ProfileId,
                    workspace,
                    RunId: Guid.NewGuid(),
                    RunRevision: 1,
                    UserTurnId: Guid.NewGuid(),
                    ToolCallId: "batch-call"
                ),
                new AgentToolRequest(SubagentConstants.DelegateTasksToolId, argumentsJson)
            );

            Assert.False(result.IsError);
            Assert.Equal(2, childExecutor.Requests.Count);
            Assert.Contains("<task_result", result.Content, StringComparison.Ordinal);
            Assert.Contains("Researcher", result.Content, StringComparison.Ordinal);
            Assert.Contains("Reviewer", result.Content, StringComparison.Ordinal);
            using var payloadDocument = JsonDocument.Parse(result.StructuredPayloadJson!);
            Assert.Equal(2, payloadDocument.RootElement.GetProperty("tasks").GetArrayLength());
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task SubagentDelegateTasksTool_RejectsMutatingSubagents(bool background, bool toolInstalled, bool supportsBackground)
    {
        const string toolId = "write_file";
        var now = DateTimeOffset.UtcNow;
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-batch-mutation-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var service = new SubagentService(new SubagentStore(new TestPackageContext(rootPath)));
            var subagent = service.CreateSubagent("Builder");
            SaveSubagent(service,
                subagent.SubagentId,
                subagent.DisplayName,
                "Implements delegated changes.",
                subagent.Instructions,
                null,
                null,
                [
                    new AgentProfileSelectableCapabilityAssignmentRecord(
                        AgentProfileSelectableCapabilityKinds.Tool,
                        toolId
                    ),
                ]
            );
            var profile = new AgentProfileRecord(
                "profile-1",
                "Parent",
                null,
                null,
                "provider",
                "model",
                null,
                null,
                now,
                now,
                [],
                [
                    new AgentProfileSelectableCapabilityAssignmentRecord(
                        AgentProfileSelectableCapabilityKinds.Subagent,
                        subagent.SubagentId,
                        SubagentConstants.PackageId
                    ),
                ],
                SubagentConstants.OrchestratedBehaviorLoopId
            );
            var session = new AgentSessionRecord(
                Guid.NewGuid(),
                "Parent Session",
                AgentSessionState.Active,
                now,
                now,
                ProfileId: profile.ProfileId,
                BehaviorLoopId: profile.BehaviorLoopId
            );
            var workspace = new AgentWorkspaceRecord("workspace", "Workspace", null, now, now);
            var childExecutor = new CapturingChildRunExecutor();
            using var extensionCatalog = new TestExtensionCatalog();
            extensionCatalog.AddBehaviorLoop(new OrchestratedAgentBehaviorLoop(), SubagentConstants.PackageId);
            if (supportsBackground)
            {
                extensionCatalog.AddBehaviorLoop(new DefaultAgentBehaviorLoop(
                    new AgentSystemPromptComposer(extensionCatalog.SystemPromptContributors)), "younics.ai.agent");
            }
            extensionCatalog.AddRuntimeCatalog(
                new TestRuntimeCatalog([profile], [session], [workspace])
            );
            extensionCatalog.AddProvider(RegressionTestBindings.ChildRunExecutor, childExecutor, "younics.ai.agent",
                providerId: "agent.child.runs");
            if (toolInstalled) extensionCatalog.AddTool(new TestMutableTool(toolId));
            var feature = extensionCatalog.CreateSubagentFeature(service);
            using var featureProbe = new GeneratedToolSourceProbe(
                extensionCatalog, feature, SubagentConstants.PackageId);
            var argumentsJson = JsonSerializer.Serialize(
                new
                {
                    background,
                    tasks = new[]
                    {
                        new
                        {
                            description = "Build",
                            prompt = "Implement the change.",
                            subagent_type = subagent.SubagentId,
                        },
                    },
                }
            );

            var result = await featureProbe.ExecuteAsync(
                new AgentToolExecutionContext(
                    session.SessionId,
                    profile.ProfileId,
                    workspace,
                    RunId: Guid.NewGuid(),
                    RunRevision: 1,
                    UserTurnId: Guid.NewGuid(),
                    ToolCallId: "batch-call"
                ),
                new AgentToolRequest(SubagentConstants.DelegateTasksToolId, argumentsJson)
            );

            Assert.True(result.IsError);
            Assert.Equal(supportsBackground ? "subagent-batch-not-read-only" : "subagent-background-unavailable", result.ErrorCode);
            Assert.Empty(childExecutor.Requests);
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public async Task SubagentTaskPresentation_ResolvesSubagentIdToDisplayName()
    {
        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "sunder-subagent-presentation-tests",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            var store = new SubagentStore(new TestPackageContext(rootPath));
            var service = new SubagentService(store);
            var subagent = service.CreateSubagent("Researcher");
            using var extensions = new TestExtensionCatalog();
            var feature = extensions.CreateSubagentFeature(service);
            using var featureProbe = new GeneratedToolSourceProbe(
                extensions, feature, SubagentConstants.PackageId);
            var argumentsJson = JsonSerializer.Serialize(
                new
                {
                    description = "Research",
                    prompt = "Do research",
                    subagent_type = subagent.SubagentId,
                }
            );

            var presentation = await featureProbe.PresentationAsync(
                new AgentToolPresentationRequest(
                    SubagentConstants.TaskToolId,
                    argumentsJson,
                    ResultSummary: null,
                    TextContent: null,
                    StructuredPayloadJson: null,
                    SourcesJson: null,
                    IsError: false,
                    ErrorCode: null,
                    BackendId: null
                )
            );

            Assert.NotNull(presentation);
            Assert.Equal("Researcher subagent · Research", presentation!.HeaderText);
            Assert.Contains(
                "Subagent: Researcher subagent",
                presentation.DetailMarkdown,
                StringComparison.Ordinal
            );
            Assert.DoesNotContain(
                subagent.SubagentId,
                presentation.HeaderText,
                StringComparison.OrdinalIgnoreCase
            );
        }
        finally
        {
            try
            {
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }
            }
            catch
            {
                // Test cleanup should not hide assertion failures.
            }
        }
    }

    [Fact]
    public async Task RunChildAsync_ReusesChildSession_WhenTaskIdMatches()
    {
        var provider = new ScriptedProvider((_, requestIndex) => Complete($"done-{requestIndex}"));
        using var runtime = AgentTestRuntime.Create(provider);
        var parentSessionId = await runtime.CreateSessionAsync("noop");
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        var childProfile = runtime.CurrentProfile with
        {
            ProfileId = "child-profile",
            DisplayName = "Child Agent",
            ModelBindings =
            [
                new AgentProfileModelBindingRecord(
                    "child-profile",
                    AgentModelCapabilityKinds.Chat,
                    "test-provider",
                    "test-model",
                    null,
                    DateTimeOffset.UtcNow
                ),
            ],
            SelectableCapabilityAssignments = [],
            IsInternal = true,
        };

        var first = await runtime.RunCoordinator.RunChildAsync(
            new AgentChildRunRequest(
                parentSessionId,
                Guid.NewGuid(),
                1,
                "task-call-1",
                runtime.CurrentWorkspaceId,
                "task-123",
                childProfile,
                "First task prompt.",
                "Task 123"
            )
        );
        var second = await runtime.RunCoordinator.RunChildAsync(
            new AgentChildRunRequest(
                parentSessionId,
                Guid.NewGuid(),
                2,
                "task-call-2",
                runtime.CurrentWorkspaceId,
                "task-123",
                childProfile,
                "Second task prompt.",
                "Task 123"
            )
        );

        Assert.Equal(AgentRunStatus.Completed, first.Status);
        Assert.Equal(AgentRunStatus.Completed, second.Status);
        Assert.Equal(first.SessionId, second.SessionId);
        var childSession = Assert.Single(
            runtime.SessionService.ListSessions(),
            session =>
                session.ParentSessionId == parentSessionId
                && string.Equals(session.TaskId, "task-123", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(first.SessionId, childSession.SessionId);
        Assert.Equal(runtime.CurrentWorkspaceId, childSession.WorkspaceId);
        var other = runtime.WorkspaceService.CreateWorkspace("Other");
        runtime.Store.UpdateSession(childSession with { WorkspaceId = other.WorkspaceId });
        var denied = await runtime.RunCoordinator.RunChildAsync(new AgentChildRunRequest(
            parentSessionId, Guid.NewGuid(), 3, "task-call-3", runtime.CurrentWorkspaceId, "task-123",
            childProfile with { DisplayName = "Changed" }, "Must not run.", "Task 123"));
        Assert.Equal(AgentRunStatus.Failed, denied.Status);
        Assert.Equal(Guid.Empty, denied.SessionId);
        Assert.Equal(other.WorkspaceId, runtime.SessionService.GetSession(childSession.SessionId)?.WorkspaceId);
        Assert.Equal(childProfile.DisplayName, runtime.ProfileService.GetProfile(childProfile.ProfileId)?.DisplayName);
        Assert.Equal(2, provider.Requests.Count);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("replace")]
    [InlineData("rollback")]
    [InlineData("rollback-reused")]
    public async Task JoinedChildren_CommittedParentTransitionCancelsEveryRunEvenWhenCallbacksFail(string operation)
    {
        var provider = new ScriptedProvider((_, _) => ToolRequest("delegation", "delegate_tasks", """{"tasks":[{},{}]}"""));
        using var runtime = AgentTestRuntime.Create(provider);
        var children = new List<AgentDurableRunKey>();
        runtime.ExtensionCatalog.AddTool(new TestTool("delegate_tasks", isReadOnly: false, execute: context =>
        {
            var key = new AgentDurableRunKey(context.RunId!.Value, context.SessionId!.Value, context.RunRevision!.Value);
            var profile = runtime.CurrentProfile with { ProfileId = "reviewer", ModelBindings = null, SelectableCapabilityAssignments = [] };
            for (var slot = 0; slot < 2; slot++)
            {
                var child = runtime.Store.StageChildAdmission(new(key.SessionId, key.RunId, key.RunRevision, context.ToolCallId!,
                    runtime.CurrentWorkspaceId, null, profile, "Review the change.", "Reviewer"), slot);
                children.Add(child.Admission.Run.Key);
            }
            return runtime.Store.ReadChildAdmissionReceipts(key, context.ToolCallId!)!;
        }), AgentDelegationProtocol.SubagentsPackage);
        var parent = await runtime.CreateSessionAsync("delegate_tasks");
        runtime.PermissionService.SetSessionUnrestrictedMode(parent, true);
        await runtime.RunCoordinator.QueueUserMessageAsync(parent, runtime.CurrentProfileId, "Delegate.", runtime.CurrentWorkspaceId);
        var waiting = runtime.Store.GetLatestRun(parent)!;
        Assert.Equal(AgentDurableRunStatus.WaitingForChildren, waiting.Status);
        Assert.Equal(2, children.Count);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        using var owner = new CancellationTokenSource();
        var callbackFailure = new InvalidOperationException("Failed child cancellation.");
        using var replacement = new CancellationTokenSource();
        var later = children[1] with { RunId = Guid.NewGuid(), RunRevision = children[1].RunRevision + 1 };
        var parentGateAvailable = false;
        using var callback = first.Token.Register(() =>
        {
            // A token callback may re-enter the parent. It must observe the
            // committed transition without waiting on the Stop operation.
            using var attempt = new CancellationTokenSource();
            var entry = AgentSessionTransitionGate.Shared.EnterAsync(parent, attempt.Token);
            parentGateAvailable = entry.IsCompletedSuccessfully;
            if (!parentGateAvailable) attempt.Cancel();
            try { entry.GetAwaiter().GetResult().Dispose(); }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            throw callbackFailure;
        });
        var handles = new[] { (children[0], first), (children[1], second), (waiting.Key, owner) };
        foreach (var (key, lifetime) in handles)
            Assert.True(runtime.ActiveRunRegistry.Activate(key.SessionId, new(key.RunId, key.RunRevision,
                DateTimeOffset.UtcNow, runtime.CurrentProfileId, "Unwinding.", lifetime)).IsAccepted);
        try
        {
            if (operation == "stop")
            {
                var error = await Assert.ThrowsAsync<AggregateException>(() => runtime.RunCoordinator.StopAsync(parent));
                Assert.Same(callbackFailure, Assert.Single(error.InnerExceptions));
            }
            else
            {
                var failure = new InvalidOperationException("Failed after commit.");
                runtime.Store.AfterUserTurnAdmissionCommit = () =>
                {
                    if (operation == "rollback-reused")
                        Assert.True(runtime.ActiveRunRegistry.Activate(later.SessionId, new(later.RunId, later.RunRevision,
                            DateTimeOffset.UtcNow, runtime.CurrentProfileId, "Later.", replacement)).IsAccepted);
                    throw failure;
                };
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => operation is "rollback" or "rollback-reused"
                    ? runtime.RunCoordinator.RollbackAndQueueUserMessageAsync(parent, waiting.UserTurnId!.Value,
                        runtime.CurrentProfileId, "Replace the delegation.", runtime.CurrentWorkspaceId, [])
                    : runtime.RunCoordinator.QueueUserMessageAsync(parent, runtime.CurrentProfileId,
                        "New request.", runtime.CurrentWorkspaceId)));
            }
            Assert.True(first.IsCancellationRequested);
            Assert.True(second.IsCancellationRequested);
            Assert.True(owner.IsCancellationRequested);
            Assert.True(parentGateAvailable);
            Assert.False(replacement.IsCancellationRequested);
            if (operation == "rollback-reused")
                Assert.True(runtime.ActiveRunRegistry.IsCurrent(later.SessionId, later.RunId, later.RunRevision));
            Assert.Single(provider.Requests);
        }
        finally
        {
            foreach (var (key, _) in handles)
                runtime.ActiveRunRegistry.Complete(key.SessionId, key.RunId, key.RunRevision);
            runtime.ActiveRunRegistry.Complete(later.SessionId, later.RunId, later.RunRevision);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_StopsParentSessionTree(bool damagedCommandJournal)
    {
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done"))
        );
        var parentSessionId = await runtime.CreateSessionAsync("noop");
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        var childSession = runtime.SessionService.CreateSession(
            "Child Session",
            parentSessionId: parentSessionId,
            rootSessionId: parentSession.RootSessionId ?? parentSession.SessionId,
            profileId: runtime.CurrentProfileId,
            agentKind: "subagent"
        );
        var grandchildSession = runtime.SessionService.CreateSession(
            "Grandchild Session",
            parentSessionId: childSession.SessionId,
            rootSessionId: parentSession.RootSessionId ?? parentSession.SessionId,
            profileId: runtime.CurrentProfileId,
            agentKind: "subagent"
        );
        var completedChildSession = runtime.SessionService.CreateSession(
            "Completed Child Session",
            parentSessionId: parentSessionId,
            rootSessionId: parentSession.RootSessionId ?? parentSession.SessionId,
            profileId: runtime.CurrentProfileId,
            agentKind: "subagent"
        );
        runtime.SessionService.SaveCheckpoint(
            parentSessionId,
            1,
            AgentRunStatus.Running,
            "Parent running."
        );
        runtime.SessionService.SaveCheckpoint(
            childSession.SessionId,
            1,
            AgentRunStatus.Running,
            "Child running."
        );
        runtime.SessionService.SaveCheckpoint(
            grandchildSession.SessionId,
            1,
            AgentRunStatus.WaitingForApproval,
            "Grandchild waiting."
        );
        runtime.SessionService.SaveCheckpoint(
            completedChildSession.SessionId,
            1,
            AgentRunStatus.Completed,
            "Completed child."
        );

        if (damagedCommandJournal)
        {
            var context = new TestPackageContext(runtime.RootPath);
            var key = $"run.shell-command.v1.{parentSessionId:N}.{Guid.NewGuid():N}";
            await context.Storage.State.SetValueAsync(key, "{");
            var commands = new AgentRunShellCommands(context, runtime.SessionService, runtime.ActiveRunRegistry,
                null!, AgentSessionTransitionGate.Shared);
            var coordinator = new AgentRunStopCoordinator(runtime.SessionService, runtime.PermissionService,
                runtime.MemoryCoordinator, runtime.ActiveRunRegistry, runtime.ProfileService, shellCommands: commands);
            await Assert.ThrowsAnyAsync<JsonException>(() => coordinator.StopAsync(parentSessionId));
        }
        var checkpoint = damagedCommandJournal ? runtime.SessionService.GetLatestCheckpoint(parentSessionId)
            : await runtime.RunCoordinator.StopAsync(parentSessionId);

        Assert.NotNull(checkpoint);
        Assert.Equal(AgentRunStatus.Stopped, checkpoint!.Status);
        Assert.Equal(
            AgentRunStatus.Stopped,
            runtime.SessionService.GetLatestCheckpoint(childSession.SessionId)!.Status
        );
        Assert.Equal(
            AgentRunStatus.Stopped,
            runtime.SessionService.GetLatestCheckpoint(grandchildSession.SessionId)!.Status
        );
        Assert.Equal(
            AgentRunStatus.Completed,
            runtime.SessionService.GetLatestCheckpoint(completedChildSession.SessionId)!.Status
        );
        Assert.Equal(
            AgentSessionState.Stopped,
            runtime.SessionService.GetSession(childSession.SessionId)!.State
        );
        Assert.Equal(
            AgentSessionState.Stopped,
            runtime.SessionService.GetSession(grandchildSession.SessionId)!.State
        );
    }
}
