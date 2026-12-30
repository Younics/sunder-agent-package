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

namespace Sunder.Package.Agent.Tests;

extern alias McpApp;
using AgentMcpSettingsViewModel = McpApp::Sunder.Package.Agent.Mcp.AgentMcpSettingsViewModel;
using McpStatusKind = McpApp::Sunder.Package.Agent.Mcp.McpStatusKind;

public sealed partial class AgentRunCoordinatorTests
{
    [Fact]
    public async Task ReadOnlyMediaResultsAreBoundToFreshCallsInParallelAndAcrossCycles()
    {
        const string args = """{"path":"sample.bin"}""";
        var first = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGO4I2fzHwAFRgI258Nk7wAAAABJRU5ErkJggg==");
        var changed = "GIF89a changed"u8.ToArray();
        var tool = new TestTool("read", concurrencyMode: AgentToolConcurrencyMode.ParallelSafe, execute: context =>
            new("read", "Read sample.bin", "Read media from sample.bin.", context.ToolCallId == "changed"
                ? AgentToolMedia.Encode("image/gif", changed) : AgentToolMedia.Encode("image/png", first)));
        var provider = new ScriptedProvider((_, cycle) => cycle switch
        {
            1 => ToolRequests(new("initial", "read", args), new("repeat", "read", args)),
            2 => ToolRequest("unchanged", "read", args),
            3 => ToolRequest("changed", "read", args),
            4 => Complete("Inspected both versions."),
            _ => throw new InvalidOperationException("Unexpected repeat."),
        }, supportsMultipleToolCalls: true, supportsImageInput: true);
        using var runtime = AgentTestRuntime.Create(provider);
        runtime.ExtensionCatalog.AddTool(tool, "younics.ai.agent.tools.files");
        var session = await runtime.CreateSessionAsync("read");
        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            session, runtime.CurrentProfileId, "Inspect sample.bin.", runtime.CurrentWorkspaceId);
        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        Assert.Equal(4, tool.ExecutionCount);
        Assert.Equal(4, provider.Requests.Count);
        Assert.Equal("repeat", Assert.Single(provider.ToolMediaByRequest[1]).Key);
        Assert.Equal(first, provider.ToolMediaByRequest[1]["repeat"]);
        Assert.Contains("Same bytes", provider.Requests[1].Turns.SelectMany(turn => turn.Items)
            .Single(item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "initial").TextContent);
        Assert.False(RequestContainsUserText(provider.Requests[1], "unchanged media"));
        Assert.Equal("unchanged", Assert.Single(provider.ToolMediaByRequest[2]).Key);
        Assert.Equal(first, provider.ToolMediaByRequest[2]["unchanged"]);
        Assert.True(RequestContainsUserText(provider.Requests[2], "unchanged media"));
        Assert.Equal("changed", Assert.Single(provider.ToolMediaByRequest[3]).Key);
        Assert.Equal(changed, provider.ToolMediaByRequest[3]["changed"]);
        Assert.False(RequestContainsUserText(provider.Requests[3], "unchanged media"));
        Assert.Equal(2, runtime.Store.ListReferencedAttachmentPaths().Count);
        Assert.All(runtime.Store.ListToolExecutions(session), execution =>
        {
            Assert.NotNull(execution.StartedAtUtc);
            Assert.Null(runtime.ToolService.GetPreparedInvocation(execution.ExecutionId));
        });
    }

    [Fact]
    public async Task ReadOnlyMediaResultsYieldToCurrentUploadsWhenTheCombinedRequestIsTooLarge()
    {
        var current = new byte[21 * 1024 * 1024];
        "GIF89a"u8.CopyTo(current);
        var media = new byte[AgentToolMedia.MaximumBytes];
        "GIF89a"u8.CopyTo(media);
        var tool = new TestTool("read", concurrencyMode: AgentToolConcurrencyMode.ParallelSafe, execute: context =>
        {
            var bytes = media.ToArray();
            if (context.ToolCallId == "earlier") bytes[^1] = 1;
            return new("read", "Read file", "Media.", AgentToolMedia.Encode("image/gif", bytes));
        });
        var provider = new ScriptedProvider((_, cycle) => cycle == 1
            ? ToolRequests(new("earlier", "read", """{"path":"one.gif"}"""), new("latest", "read", """{"path":"two.gif"}"""))
            : Complete("Compared the available files."), supportsMultipleToolCalls: true, supportsImageInput: true);
        using var runtime = AgentTestRuntime.Create(provider);
        runtime.ExtensionCatalog.AddTool(tool, "younics.ai.agent.tools.files");
        var session = await runtime.CreateSessionAsync("read");
        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            session, runtime.CurrentProfileId, "Compare images.", runtime.CurrentWorkspaceId,
            [new AgentAttachmentUploadRequest("current.gif", "image/gif", current)]);
        Assert.True(checkpoint.Status == AgentRunStatus.Completed, checkpoint.Summary);
        Assert.Equal(2, tool.ExecutionCount);
        Assert.Equal([current.LongLength, current.LongLength], provider.DataContentBytesByRequest);
        var included = Assert.Single(provider.ToolMediaByRequest[1]);
        Assert.Equal("latest", included.Key);
        Assert.True(included.Value.AsSpan().SequenceEqual(media));
        var earlier = provider.Requests[1].Turns.SelectMany(turn => turn.Items)
            .Single(item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "earlier");
        Assert.Contains("request size limit", earlier.TextContent);
        Assert.Equal(3, runtime.Store.ListReferencedAttachmentPaths().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolMediaQuotaReportsTheExhaustedBudgetAndRejectsInvalidMediaSeparately(bool bytes)
    {
        var valid = AgentToolMedia.Encode("image/gif", "GIF89a fixture"u8.ToArray());
        var tool = new TestTool("read", execute: context => new("read", "Read sample.gif", "Media.",
            context.ToolCallId == "invalid" ? valid.Replace("image/gif", "image/png", StringComparison.Ordinal) : valid));
        var provider = new ScriptedProvider((_, cycle) => cycle == 1
            ? ToolRequest("full", "read", "{}") : Complete("Storage full."), supportsImageInput: true);
        using var runtime = AgentTestRuntime.Create(provider, tool);
        var session = await runtime.CreateSessionAsync("read");
        var workspace = runtime.WorkspaceService.GetWorkspace(runtime.CurrentWorkspaceId)!;
        var run = Guid.NewGuid();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGO4I2fzHwAFRgI258Nk7wAAAABJRU5ErkJggg==");
        for (var index = 0; index < (bytes ? 1 : 64); index++)
        {
            var stored = await runtime.AttachmentService.StoreToolImageAsync(session, Guid.NewGuid(), png, default);
            if (!bytes) continue;
            using var fill = File.OpenWrite(runtime.AttachmentService.GetAttachmentContentPath(stored.Metadata));
            fill.SetLength(32 * 1024 * 1024);
        }
        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            session, runtime.CurrentProfileId, "Read sample.gif.", runtime.CurrentWorkspaceId);
        Assert.True(checkpoint.Status == AgentRunStatus.Completed, checkpoint.Summary);
        var execution = Assert.Single(runtime.Store.ListToolExecutions(session));
        Assert.NotNull(execution.StartedAtUtc);
        var result = Assert.IsType<AgentToolResult>(runtime.Store.GetToolExecutionResult(execution.ExecutionId));
        Assert.True(result.IsError);
        Assert.Equal("tool-media-quota-exceeded", result.ErrorCode);
        Assert.Contains(bytes ? "32 MiB" : "64", result.Summary);
        Assert.Contains("new session", result.Summary);
        Assert.NotNull(result.Content);
        Assert.Contains(bytes ? "32 MiB" : "64", result.Content);
        Assert.Contains("new session", result.Content);
        Assert.Contains("omitted", result.Content);
        Assert.Contains("Do not retry", result.Content);
        Assert.Null(result.StructuredPayloadJson);
        var header = Assert.Single(runtime.Store.ListRecentTranscriptHeaders(session, 10).SelectMany(turn => turn.Items),
            item => item.ToolExecutionId == execution.ExecutionId);
        Assert.Equal(AgentTurnItemKind.ToolCall, header.Kind);
        Assert.Equal("full", header.CallId);
        Assert.True(header.IsToolHeaderProjection && header.IsError);
        Assert.Equal(result.Summary, header.ToolErrorSummary);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Empty(provider.ToolMediaByRequest[1]);
        var model = Assert.Single(provider.Requests[1].Turns.SelectMany(turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "full");
        Assert.Contains("tool-media-quota-exceeded", model.TextContent);
        Assert.Contains(result.Content, model.TextContent);
        var invalid = await runtime.ToolService.ExecuteAsync("read", "{}", session, runtime.CurrentProfileId, workspace,
            runId: run, runRevision: 1, toolCallId: "invalid");
        Assert.Equal("tool-image-invalid", invalid.ErrorCode);
        Assert.Equal(2, tool.ExecutionCount);
    }

    [Fact]
    public async Task DurableQuestion_ReleasesDispatcherSlotsAndResumesOnlyItsRunWithoutGrantingPermission()
    {
        const string answer = "Use the blue version";
        const string arguments = """{"question":"Which version?","options":["Blue","Green"]}""";
        var inspect = new TestTool("inspect", concurrencyMode: AgentToolConcurrencyMode.ParallelSafe);
        var provider = new ScriptedProvider((request, _) =>
        {
            var items = request.Turns.SelectMany(turn => turn.Items);
            return items.Any(item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "choice")
                ? Complete("Used the answer.")
                : ToolRequests(new("choice", "question", arguments), new("inspect-version", "inspect", "{}"));
        }, supportsMultipleToolCalls: true);
        using var runtime = AgentTestRuntime.Create(provider, inspect);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, new AgentQuestionToolSource(), AgentQuestionToolSource.Owner);
        var first = await runtime.CreateSessionAsync("question", "inspect");
        using var changes = new AgentRuntimeChangeHub(runtime.ProfileService, runtime.WorkspaceService, runtime.SessionService);
        using var transfers = new AgentAttachmentTransferService(new TestPackageContext(runtime.RootPath));
        var handler = new AgentRunCommandHandler(runtime.RunCoordinator, runtime.SessionService, transfers, changes);
        await runtime.Dispatcher.StartAsync();
        var pending = new List<AgentPendingQuestion>();
        // A fifth session must reach its own question while all four earlier questions are still pending.
        for (var index = 0; index < 5; index++)
        {
            var session = index == 0 ? first : runtime.SessionService.CreateSession($"Session {index}",
                workspaceId: runtime.CurrentWorkspaceId).SessionId;
            var admission = await handler.HandleAsync(new AgentRunCommand(AgentRunCommandKind.Start, session,
                runtime.CurrentProfileId, "Choose a version.", runtime.CurrentWorkspaceId));
            await WaitUntilAsync(() => runtime.Store.GetPendingQuestion(session) is not null
                || runtime.Store.GetRun(admission.RunId!.Value)?.FinishedAtUtc is not null, TimeSpan.FromSeconds(15));
            var question = Assert.IsType<AgentPendingQuestion>(runtime.Store.GetPendingQuestion(session));
            Assert.Equal(admission.RunId, question.RunId);
            Assert.Empty(runtime.PermissionService.ListPendingRequests(session));
            pending.Add(question);
        }
        var chosen = pending[2];
        var command = new AgentRunCommand(AgentRunCommandKind.AnswerQuestion, chosen.SessionId,
            UserMessage: answer, ExpectedRunRevision: chosen.RunRevision, QuestionId: chosen.QuestionId);
        var acknowledged = await handler.HandleAsync(command);
        Assert.Equal(chosen.QuestionId, acknowledged.QuestionId);
        Assert.Equal(chosen.RunId, acknowledged.RunId);
        await WaitUntilAsync(() => runtime.Store.GetRun(chosen.RunId)?.FinishedAtUtc is not null, TimeSpan.FromSeconds(15));
        Assert.Equal(AgentDurableRunStatus.Completed, runtime.Store.GetRun(chosen.RunId)?.Status);
        Assert.Equal(chosen.RunId, (await handler.HandleAsync(command)).RunId);
        Assert.Equal(6, provider.Requests.Count);
        var result = Assert.Single(provider.Requests[^1].Turns.SelectMany(turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "choice");
        Assert.Contains(answer, result.TextContent);
        var sibling = Assert.Single(runtime.Store.ListToolExecutions(chosen.SessionId), execution => execution.CallId == "inspect-version");
        Assert.Null(sibling.StartedAtUtc);
        Assert.Equal(0, inspect.ExecutionCount);
        Assert.Equal("tool-batch-canceled", runtime.Store.GetToolExecutionResult(sibling.ExecutionId)?.ErrorCode);
        Assert.Single(runtime.SessionService.ListTurns(chosen.SessionId), turn => turn.Role == AgentMessageRole.User);
        Assert.Empty(runtime.Store.ListSessionPermissionApprovals(chosen.SessionId));
        foreach (var other in pending.Where(question => question != chosen))
            Assert.Equal(other.QuestionId, runtime.Store.GetPendingQuestion(other.SessionId)?.QuestionId);
    }

    [Fact]
    public async Task CorrectiveArgumentFeedbackReachesTheNextProviderCycleAndStillCountsToolUsage()
    {
        const string toolId = "mutate";
        var source = new PermissionAwareMutationToolSource(toolId)
        {
            ArgumentValidator = request => request.ArgumentsJson.Contains("newString", StringComparison.Ordinal)
                ? null : new(toolId, "Missing replacement text.", Content: "Supply oldString and newString.",
                    IsError: true, ErrorCode: "files-arguments-invalid"),
        };
        var provider = new ScriptedProvider((request, index) =>
        {
            if (index == 1) return ToolRequest("invalid-call", toolId, "{\"path\":\"File.cs\"}");
            if (index == 2)
            {
                Assert.Equal(0, source.ExecutionCount);
                Assert.Equal(0, source.PermissionResolutionCount);
                Assert.Contains(request.Turns, turn => turn.Kind == AgentTurnKind.ToolResult
                    && turn.Items.Any(item => item.Kind == AgentTurnItemKind.ToolResult && item.CallId == "invalid-call"
                        && item.TextContent?.Contains("Supply oldString and newString", StringComparison.Ordinal) == true));
                return ToolRequest("corrected-call", toolId, "{\"path\":\"File.cs\",\"oldString\":\"old\",\"newString\":\"new\"}");
            }
            return Complete("Only the corrected invocation executed.");
        });
        using var runtime = AgentTestRuntime.Create(provider);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        runtime.PermissionService.SaveOverride("test.mutate", "test-boundary", AgentPermissionDecision.Allow);
        var session = await runtime.CreateSessionAsync(toolId);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(session, runtime.CurrentProfileId,
            "Edit the file using valid replacement arguments.", runtime.CurrentWorkspaceId);

        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        Assert.Equal(1, source.ExecutionCount);
        Assert.Equal(3, provider.Requests.Count);
        Assert.Equal(2, runtime.SessionService.GetLatestRun(session)?.ToolCallCount);
        var invalid = Assert.Single(runtime.Store.ListToolExecutions(session), execution => execution.CallId == "invalid-call");
        Assert.Null(invalid.StartedAtUtc);
        Assert.Equal(AgentToolExecutionStatus.Failed, invalid.Status);
    }

    [Fact]
    public async Task QueueUserMessageAsync_RunsParallelSafeToolCallsConcurrently()
    {
        const string firstToolId = "first_parallel_tool";
        const string secondToolId = "second_parallel_tool";

        var provider = new ScriptedProvider(
            (request, requestIndex) =>
                requestIndex switch
                {
                    1 =>
                    [
                        ToolRequests(
                            new AgentToolCallRequest("call-1", firstToolId, "{\"value\":1}"),
                            new AgentToolCallRequest("call-2", secondToolId, "{\"value\":2}")
                        ),
                    ],
                    2 => [AssertAndComplete(request, firstToolId, "call-1")],
                    _ => throw new Xunit.Sdk.XunitException(
                        $"Unexpected provider request {requestIndex}."
                    ),
                },
            supportsMultipleToolCalls: true
        );
        var tracker = new ConcurrentToolExecutionTracker();
        var firstTool = new ConcurrentTrackingTool(firstToolId, tracker, AgentToolConcurrencyMode.ParallelSafe);
        var secondTool = new ConcurrentTrackingTool(secondToolId, tracker, AgentToolConcurrencyMode.ParallelSafe);
        using var runtime = AgentTestRuntime.Create(provider, firstTool, secondTool);
        var sessionId = await runtime.CreateSessionAsync(firstToolId);
        var profile = runtime.CurrentProfile;
        runtime.ProfileService.SaveProfile(
            profile.ProfileId,
            profile.DisplayName,
            profile.Description,
            profile.Instructions,
            profile.ChatProviderId,
            profile.ChatModelId,
            profile.EmbeddingProviderId,
            profile.EmbeddingModelId,
            selectableCapabilityAssignments:
            [
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Tool,
                    firstToolId
                ),
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Tool,
                    secondToolId
                ),
            ]
        );

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use both tools.",
            runtime.CurrentWorkspaceId
        );

        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        Assert.Equal(1, firstTool.ExecutionCount);
        Assert.Equal(1, secondTool.ExecutionCount);
        Assert.True(tracker.MaxConcurrentExecutions >= 2);
        Assert.Contains(
            provider.Requests[1].Turns,
            turn =>
                turn.Kind == AgentTurnKind.ToolResult
                && turn.Items.Any(item => item.ToolId == secondToolId && item.CallId == "call-2")
        );
    }

    [Fact]
    public async Task QueueUserMessageAsync_PersistsCompletedParallelOutcomeBeforeChildSuspension()
    {
        const string waitingToolId = "waiting_child_tool";
        const string completedToolId = "completed_parallel_tool";
        var provider = new ScriptedProvider(
            (_, requestIndex) =>
                requestIndex == 1
                    ? [ToolRequests(
                        new AgentToolCallRequest("waiting-call", waitingToolId, "{}"),
                        new AgentToolCallRequest("completed-call", completedToolId, "{}"))]
                    : throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            supportsMultipleToolCalls: true);
        var waitingTool = new WaitingChildTool(waitingToolId);
        var completedTool = new TestTool(
            completedToolId,
            concurrencyMode: AgentToolConcurrencyMode.ParallelSafe);
        using var runtime = AgentTestRuntime.Create(provider, waitingTool, completedTool);
        var sessionId = await runtime.CreateSessionAsync(waitingToolId);
        var profile = runtime.CurrentProfile;
        runtime.ProfileService.SaveProfile(
            profile.ProfileId,
            profile.DisplayName,
            profile.Description,
            profile.Instructions,
            profile.ChatProviderId,
            profile.ChatModelId,
            profile.EmbeddingProviderId,
            profile.EmbeddingModelId,
            selectableCapabilityAssignments:
            [
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Tool,
                    waitingToolId),
                new AgentProfileSelectableCapabilityAssignmentRecord(
                    AgentProfileSelectableCapabilityKinds.Tool,
                    completedToolId),
            ]);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run both parallel tools.",
            runtime.CurrentWorkspaceId);

        Assert.True(
            checkpoint.Status == AgentRunStatus.WaitingForApproval,
            checkpoint.Summary ?? checkpoint.Status.ToString());
        Assert.Equal(1, waitingTool.ExecutionCount);
        Assert.Equal(1, completedTool.ExecutionCount);
        Assert.Contains(
            runtime.SessionService.ListTurns(sessionId),
            turn => turn.Kind == AgentTurnKind.ToolResult
                    && turn.Items.Any(item => item.CallId == "completed-call"));
        Assert.Equal(
            AgentRunStatus.WaitingForApproval,
            runtime.SessionService.GetLatestCheckpoint(sessionId)?.Status);
    }

    [Fact]
    public async Task ToolBatch_PreservesPositionAndPairsCallsAfterPermissionSuspension()
    {
        const string firstToolId = "batch_first";
        const string permissionToolId = "batch_permission";
        const string canceledToolId = "batch_canceled";
        var provider = new ScriptedProvider(
            (_, requestIndex) => requestIndex == 1
                ? [ToolRequests(
                    new AgentToolCallRequest("call-1", firstToolId, "{}"),
                    new AgentToolCallRequest("call-2", permissionToolId, "{}"),
                    new AgentToolCallRequest("call-3", canceledToolId, "{}"))]
                : throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            supportsMultipleToolCalls: true);
        var firstTool = new TestTool(
            firstToolId,
            concurrencyMode: AgentToolConcurrencyMode.ParallelSafe);
        var canceledTool = new TestTool(canceledToolId);
        using var runtime = AgentTestRuntime.Create(provider, firstTool, canceledTool);
        var permissionTool = new PermissionedToolSource(permissionToolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, permissionTool);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, permissionTool);
        var sessionId = await runtime.CreateSessionAsync(firstToolId);
        var profile = runtime.CurrentProfile;
        runtime.ProfileService.SaveProfile(
            profile.ProfileId,
            profile.DisplayName,
            profile.Description,
            profile.Instructions,
            profile.ChatProviderId,
            profile.ChatModelId,
            profile.EmbeddingProviderId,
            profile.EmbeddingModelId,
            selectableCapabilityAssignments:
            [
                new(AgentProfileSelectableCapabilityKinds.Tool, firstToolId),
                new(AgentProfileSelectableCapabilityKinds.Tool, permissionToolId),
                new(AgentProfileSelectableCapabilityKinds.Tool, canceledToolId),
            ]);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the batch.",
            runtime.CurrentWorkspaceId);

        Assert.True(
            checkpoint.Status == AgentRunStatus.WaitingForApproval,
            checkpoint.Summary ?? checkpoint.Status.ToString());
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));
        Assert.Equal("call-2", pending.CallId);
        Assert.NotNull(pending.ToolExecutionId);
        Assert.Equal(
            AgentToolExecutionStatus.Prepared,
            runtime.Store.GetToolExecution(pending.ToolExecutionId!.Value)?.Status);
        Assert.Equal(1, firstTool.ExecutionCount);
        Assert.Equal(0, permissionTool.ExecutionCount);
        Assert.Equal(0, canceledTool.ExecutionCount);
        var items = runtime.SessionService.ListTurns(sessionId).SelectMany(turn => turn.Items).ToArray();
        Assert.Contains(items, item => item.CallId == "call-1" && item.Kind == AgentTurnItemKind.ToolResult);
        Assert.Contains(items, item => item.CallId == "call-2" && item.Kind == AgentTurnItemKind.ToolCall);
        Assert.Contains(items, item => item.CallId == "call-3"
                                      && item.Kind == AgentTurnItemKind.ToolResult
                                      && item.ErrorCode == "tool-batch-canceled");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovePendingPermissionAsync_ContinuesProviderAfterApprovedToolResult(bool providerUnavailable)
    {
        const string toolId = "approval_tool";

        var provider = new ScriptedProvider(
            (request, requestIndex) =>
                requestIndex switch
                {
                    1 => ToolRequest("call-1", toolId, "{\"path\":\"~\"}"),
                    2 => AssertAndComplete(request, toolId, "call-1"),
                    _ => throw new Xunit.Sdk.XunitException(
                        $"Unexpected provider request {requestIndex}."
                    ),
                }
        );
        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(
            RegressionTestBindings.PermissionSurfaces,
            toolSource
        );
        var sessionId = await runtime.CreateSessionAsync(toolId);
        var observedPendingRequest = false;
        runtime.SessionService.SessionChanged += changedSessionId =>
        {
            if (changedSessionId == sessionId
                && runtime.PermissionService.ListPendingRequests(sessionId).Count == 1
                && runtime.SessionService.GetLatestCheckpoint(sessionId)?.Status == AgentRunStatus.WaitingForApproval)
            {
                observedPendingRequest = true;
            }
        };

        var waitingCheckpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.",
            runtime.CurrentWorkspaceId
        );

        Assert.Equal(AgentRunStatus.WaitingForApproval, waitingCheckpoint.Status);
        Assert.True(observedPendingRequest);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));
        var preparedExecution = Assert.IsType<AgentToolExecutionRecord>(
            runtime.Store.GetToolExecution(pending.ToolExecutionId!.Value));
        Assert.Equal("test.package", preparedExecution.OwnerPackageId);
        var suspendedRun = Assert.IsType<AgentDurableRunRecord>(runtime.Store.GetRun(pending.RunId));
        Assert.Equal(AgentDurableRunStatus.WaitingForApproval, suspendedRun.Status);
        Assert.IsType<AgentPermissionRunSuspension>(suspendedRun.Suspension);
        Assert.Contains(
            runtime.SessionService.ListTurns(sessionId),
            turn => turn.Kind == AgentTurnKind.ToolCall
                    && turn.Items.Any(item => item.CallId == pending.CallId));

        if (providerUnavailable) provider.DescriptorFailure = SunderRpcErrorKind.Unavailable;
        var completedCheckpoint = await runtime.RunCoordinator.ApprovePendingPermissionAsync(
            sessionId,
            pending.RequestId
        );

        Assert.NotNull(completedCheckpoint);
        Assert.Equal(AgentPendingPermissionStatus.Executed, runtime.Store.GetPermissionRequest(sessionId, pending.RequestId)?.Status);
        Assert.Equal(1, toolSource.ExecutionCount);
        Assert.Equal(providerUnavailable ? 1 : 2, provider.Requests.Count);
        Assert.Empty(runtime.PermissionService.ListPendingRequests(sessionId));
        Assert.All(
            runtime.SessionService.ListTurns(sessionId)
                .SelectMany(static turn => turn.Items)
                .Where(item => item.ToolExecutionId == preparedExecution.ExecutionId),
            item => Assert.Equal("test.package", item.ToolOwnerPackageId));
        if (providerUnavailable)
        {
            Assert.Equal(AgentRunStatus.Interrupted, completedCheckpoint.Status);
            Assert.Contains("Approved tool completed", completedCheckpoint.Summary);
            Assert.Contains("could not be reached", completedCheckpoint.Summary);
        }
        else
        {
            Assert.Equal(AgentRunStatus.Completed, completedCheckpoint.Status);
            Assert.Contains(runtime.SessionService.ListTurns(sessionId), turn =>
                turn.Role == AgentMessageRole.Assistant
                && turn.Kind == AgentTurnKind.Message
                && RenderTurnText(turn).Contains("Used the tool result", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionCommandAcknowledgesDurableClaimAndContinuationBelongsToWorkerNotRequest(bool stopOwner)
    {
        const string toolId = "owned_approval_tool";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ambient = new AsyncLocal<string?>();
        string? providerAmbient = "not-started";
        var execution = 0;
        async ValueTask BeforeExecution(CancellationToken token)
        {
            if (Interlocked.Increment(ref execution) == 1) return;
            providerAmbient = ambient.Value;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        }
        var provider = new ScriptedProvider((_, index) => index == 1
            ? ToolRequest("owned-call", toolId, "{\"path\":\"~\"}") : Complete("Approved tool continued."),
            beforeExecutionHandler: BeforeExecution);
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        var session = await runtime.CreateSessionAsync(toolId);
        await runtime.RunCoordinator.QueueUserMessageAsync(session, runtime.CurrentProfileId, "Use the protected tool.", runtime.CurrentWorkspaceId);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(session));
        using var changes = new AgentRuntimeChangeHub(runtime.ProfileService, runtime.WorkspaceService, runtime.SessionService);
        using var transfers = new AgentAttachmentTransferService(new TestPackageContext(runtime.RootPath));
        var handler = new AgentRunCommandHandler(runtime.RunCoordinator, runtime.SessionService, transfers, changes);
        using var caller = new CancellationTokenSource();
        ambient.Value = "permission-command-rpc-lineage";
        var command = handler.HandleAsync(new AgentRunCommand(AgentRunCommandKind.ApprovePermission, session,
            PermissionRequestId: pending.RequestId, ApproveForSession: true), caller.Token).AsTask();
        try
        {
            var acknowledged = await command.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(acknowledged.Checkpoint);
            caller.Cancel();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(providerAmbient);
            Assert.Equal(1, source.ExecutionCount);
            Assert.Equal(AgentPendingPermissionStatus.Executed, runtime.Store.GetPermissionRequest(session, pending.RequestId)?.Status);
            var repeated = await handler.HandleAsync(new AgentRunCommand(AgentRunCommandKind.ApprovePermission, session,
                PermissionRequestId: pending.RequestId));
            Assert.Equal(1, source.ExecutionCount);
            Assert.NotNull(repeated.Checkpoint);
            if (stopOwner) await runtime.BackgroundWork.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            else release.TrySetResult();
            await WaitUntilAsync(() => runtime.Store.GetRun(pending.RunId)?.FinishedAtUtc is not null);
            Assert.Equal(stopOwner ? AgentDurableRunStatus.Interrupted : AgentDurableRunStatus.Completed, runtime.Store.GetRun(pending.RunId)?.Status);
        }
        finally
        {
            release.TrySetResult();
            await command.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task PermissionCommandCancelledBeforeClaimCannotExecuteOrGrantSessionPermission()
    {
        const string toolId = "cancelled_approval_tool";
        using var runtime = AgentTestRuntime.Create(new ScriptedProvider((_, index) => index == 1
            ? ToolRequest("cancelled-call", toolId, "{\"path\":\"~\"}") : Complete("Must not continue.")));
        var source = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        var session = await runtime.CreateSessionAsync(toolId);
        await runtime.RunCoordinator.QueueUserMessageAsync(session, runtime.CurrentProfileId, "Use the protected tool.", runtime.CurrentWorkspaceId);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(session));
        using var changes = new AgentRuntimeChangeHub(runtime.ProfileService, runtime.WorkspaceService, runtime.SessionService);
        using var transfers = new AgentAttachmentTransferService(new TestPackageContext(runtime.RootPath));
        var handler = new AgentRunCommandHandler(runtime.RunCoordinator, runtime.SessionService, transfers, changes);
        using var caller = new CancellationTokenSource();
        using (await AgentSessionTransitionGate.Shared.EnterAsync(session))
        {
            var command = handler.HandleAsync(new AgentRunCommand(AgentRunCommandKind.ApprovePermission, session,
                PermissionRequestId: pending.RequestId, ApproveForSession: true), caller.Token).AsTask();
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command);
        }
        await runtime.BackgroundWork.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, source.ExecutionCount);
        Assert.Empty(runtime.Store.ListSessionPermissionApprovals(session));
        Assert.Equal(pending.RequestId, Assert.Single(runtime.PermissionService.ListPendingRequests(session)).RequestId);
    }

    [Fact]
    public async Task SessionChanged_CanApproveNewPendingRequestBeforeQueueCallReturns()
    {
        const string toolId = "approval_tool";
        var provider = new ScriptedProvider((request, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{\"path\":\"~\"}"),
            2 => AssertAndComplete(request, toolId, "call-1"),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, toolSource);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        Task<AgentRunCheckpointRecord?>? approvalTask = null;
        var approvalStarted = 0;
        var activeRunWasCleared = false;
        runtime.SessionService.SessionChanged += changedSessionId =>
        {
            var pending = changedSessionId == sessionId
                ? runtime.PermissionService.ListPendingRequests(sessionId).SingleOrDefault()
                : null;
            if (pending is not null
                && Interlocked.CompareExchange(ref approvalStarted, 1, 0) == 0)
            {
                activeRunWasCleared = runtime.ActiveRunRegistry.GetCurrent(
                    sessionId,
                    pending.RunId,
                    pending.RunRevision) is null;
                approvalTask = runtime.RunCoordinator.ApprovePendingPermissionAsync(
                    sessionId,
                    pending.RequestId);
            }
        };

        var waitingCheckpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.",
            runtime.CurrentWorkspaceId);
        var completedCheckpoint = await Assert.IsType<Task<AgentRunCheckpointRecord?>>(approvalTask);

        Assert.Equal(AgentRunStatus.WaitingForApproval, waitingCheckpoint.Status);
        Assert.True(activeRunWasCleared);
        Assert.Equal(AgentRunStatus.Completed, completedCheckpoint?.Status);
        Assert.Empty(runtime.PermissionService.ListPendingRequests(sessionId));
        Assert.Equal(1, toolSource.ExecutionCount);
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("edited")]
    [InlineData("removed-and-restored")]
    public async Task ApprovePendingPermission_RequiresTheSameWorkspaceAgentRevision(string change)
    {
        const string toolId = "approval_tool";
        var provider = new ScriptedProvider((_, index) => index == 1 ? ToolRequest("call-1", toolId, "{}") : Complete("done"));
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        var workspace = Assert.Single(runtime.Store.ListWorkspaces()).WorkspaceId;
        var root = Directory.CreateDirectory(Path.Combine(runtime.RootPath, "checkout")).FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        runtime.WorkspaceService.SaveWorkspacePaths(workspace, [new("project", workspace, root, true, 0, default, default)]);
        var created = await runtime.ProfileService.CreateWorkspaceProfileAsync(workspace);
        var id = created.ProfileId;
        runtime.ProfileService.SaveProfile(WorkspaceProfileId.ForEdit(created), "Reviewer", null, null, "test-provider", "test-model", null, null,
            [new(AgentProfileSelectableCapabilityKinds.Tool, toolId, source.SourceId)]);
        var session = runtime.SessionService.CreateSession("Review", profileId: id, workspaceId: workspace).SessionId;
        var waiting = await runtime.RunCoordinator.QueueUserMessageAsync(session, id, "Review", workspace);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(session));
        var path = Assert.Single(Directory.GetFiles(Path.Combine(root, ".sunder", "agents")));
        if (change == "edited")
            await File.AppendAllTextAsync(path, " ");
        else if (change == "removed-and-restored")
        {
            var original = await File.ReadAllBytesAsync(path);
            File.Delete(path);
            Assert.Empty((await runtime.ProfileService.ListWorkspaceProfilesAsync(workspace)).Profiles);
            await File.WriteAllBytesAsync(path, original);
        }
        else
            Assert.Equal(id, Assert.Single((await runtime.ProfileService.ListWorkspaceProfilesAsync(workspace)).Profiles).ProfileId);
        await runtime.RunCoordinator.AdmitPermissionDecisionAsync(session, pending.RequestId, true, true, default);
        await WaitUntilAsync(() => runtime.Store.GetRun(pending.RunId)?.FinishedAtUtc is not null);
        Assert.Empty(runtime.PermissionService.ListPendingRequests(session));
        if (change == "unchanged")
        {
            Assert.Equal(AgentDurableRunStatus.Completed, runtime.Store.GetRun(pending.RunId)?.Status);
            Assert.Equal(AgentPendingPermissionStatus.Executed, runtime.Store.GetPermissionRequest(session, pending.RequestId)?.Status);
            Assert.Equal(2, provider.Requests.Count);
            Assert.Equal(1, source.ExecutionCount);
        }
        else
        {
            Assert.Equal(AgentDurableRunStatus.Failed, runtime.Store.GetRun(pending.RunId)?.Status);
            Assert.Equal(AgentPendingPermissionStatus.Expired, runtime.Store.GetPermissionRequest(session, pending.RequestId)?.Status);
            Assert.Empty(runtime.Store.ListSessionPermissionApprovals(session));
            Assert.Single(provider.Requests);
            Assert.Equal(0, source.ExecutionCount);
        }
    }

    [Fact]
    public async Task ApprovePendingPermission_RespectsNewConfiguredDeny()
    {
        const string toolId = "approval_tool";
        var provider = new ScriptedProvider((_, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{}"),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, toolSource);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        var waiting = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.",
            runtime.CurrentWorkspaceId);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));
        runtime.PermissionService.SaveOverride(
            pending.ActionId,
            pending.BoundaryId,
            AgentPermissionDecision.Deny);

        var denied = await runtime.RunCoordinator.ApprovePendingPermissionAsync(
            sessionId,
            pending.RequestId);

        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        Assert.Equal(AgentRunStatus.Stopped, denied?.Status);
        Assert.Empty(runtime.PermissionService.ListPendingRequests(sessionId));
        Assert.Equal(0, toolSource.ExecutionCount);
        Assert.Contains(
            runtime.SessionService.ListTurns(sessionId).SelectMany(static turn => turn.Items),
            item => item.Kind == AgentTurnItemKind.ToolResult
                    && item.CallId == pending.CallId
                    && item.ErrorCode == "permission-denied");
    }

    [Theory]
    [InlineData("issuance")]
    [InlineData("revalidation")]
    [InlineData("preflight")]
    public async Task PermissionPlanning_AbortedBeforeDispatchReleasesAuthorityOnce(string stage)
    {
        const string toolId = "interrupted_permission_tool";
        using var cancellation = new CancellationTokenSource();
        var events = new RecordingPackageEventLogger();
        using var runtime = AgentTestRuntime.CreateWithLogging(new ScriptedProvider((_, index) =>
            index == 1 ? ToolRequest("call-1", toolId, "{}") : throw new Xunit.Sdk.XunitException("Unexpected resend.")), events);
        var source = new PreflightPermissionedToolSource(toolId, deferInPreflight: false)
        {
            BeforePermissionReturn = stage == "issuance" ? cancellation.Cancel : null,
            FailPreflight = true,
        };
        var target = new ReleasingResourceAuthorityExecutionTarget
        {
            OnRevalidation = stage == "revalidation" ? cancellation.Cancel : null,
            FailRelease = stage != "preflight",
        };
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ExecutionTargets, target, "test.execution.target.package");
        var session = await runtime.CreateSessionAsync(toolId);
        runtime.WorkspaceService.SavePrimaryExecutionBinding(runtime.CurrentWorkspaceId, target.Descriptor.TargetId);
        if (stage == "revalidation")
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runtime.ToolService.BuildPermissionRequestAsync(toolId, "{}", session, runtime.CurrentProfileId,
                    runtime.WorkspaceService.GetWorkspace(runtime.CurrentWorkspaceId), Guid.NewGuid(), 1,
                    Guid.NewGuid(), "call-1", cancellation.Token));
            Assert.Equal(cancellation.Token, canceled.CancellationToken);
        }
        else
        {
            runtime.PermissionService.SetSessionUnrestrictedMode(session, isEnabled: true);
            var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
                session, runtime.CurrentProfileId, "Check the tool.", runtime.CurrentWorkspaceId, cancellation.Token);
            Assert.Equal(stage == "issuance" ? AgentRunStatus.Interrupted : AgentRunStatus.Failed, checkpoint.Status);
            var execution = Assert.Single(runtime.Store.ListToolExecutions(session));
            Assert.Null(execution.StartedAtUtc);
            Assert.Null(runtime.ToolService.GetPreparedInvocation(execution.ExecutionId));
            Assert.Null(runtime.ToolService.GetPreparedResourceCapabilities(execution.ExecutionId));
        }
        Assert.Equal(stage == "preflight" ? 1 : 0, source.PreflightCount);
        Assert.Equal(0, source.ExecutionCount);
        Assert.Equal(["test-transient-outside-authority"], target.ReleasedCapabilities);
        var warnings = events.Events.Where(e => e.EventName == "tool.authority.release_failed");
        if (stage != "preflight")
        {
            var warning = Assert.Single(warnings);
            Assert.Equal("test.execution.target.package", warning.Attributes["package.id"]);
            Assert.Null(warning.Exception);
            Assert.DoesNotContain("test-transient-outside-authority", warning.Message);
        }
        else Assert.Empty(warnings);
    }

    [Fact]
    public async Task PendingPermissionPersistenceFailure_ReleasesPreparedResourceAuthority()
    {
        const string toolId = "persistence_failure_authority_tool";
        var provider = new ScriptedProvider((_, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{}"),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new PreflightPermissionedToolSource(toolId, deferInPreflight: false);
        var target = new ReleasingResourceAuthorityExecutionTarget();
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        runtime.ExtensionCatalog.AddProvider(
            RegressionTestBindings.ExecutionTargets,
            target,
            "test.execution.target.package");
        var sessionId = await runtime.CreateSessionAsync(toolId);
        runtime.WorkspaceService.SavePrimaryExecutionBinding(
            runtime.CurrentWorkspaceId,
            target.Descriptor.TargetId);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = runtime.Store.DatabasePath,
            Pooling = false,
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER FailPendingPermissionInsert
                BEFORE INSERT ON AgentPendingPermissionRequests
                BEGIN
                    SELECT RAISE(ABORT, 'injected pending-permission persistence failure');
                END;
                """;
            command.ExecuteNonQuery();
        }

        try
        {
            await runtime.RunCoordinator.QueueUserMessageAsync(
                sessionId,
                runtime.CurrentProfileId,
                "Trigger permission persistence failure.",
                runtime.CurrentWorkspaceId);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
        }

        Assert.Equal(["test-transient-outside-authority"], target.ReleasedCapabilities);
        Assert.Empty(runtime.PermissionService.ListPendingRequests(sessionId));
    }

    [Fact]
    public async Task ToolPreflight_DefersBeforeLedgerStartAndForcesPromptContextRefresh()
    {
        const string toolId = "preflight_deferred_tool";
        const string errorCode = "test-preflight-deferred";
        var provider = new ScriptedProvider(
            (request, requestIndex) => requestIndex switch
            {
                1 => ToolRequest("call-1", toolId, "{}"),
                2 => AssertErroredToolResultAndComplete(
                    request,
                    toolId,
                    "call-1",
                    errorCode,
                    "No mutation was dispatched."),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new PreflightPermissionedToolSource(
            toolId,
            deferInPreflight: true,
            deferredErrorCode: errorCode);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PromptContextContributors, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        runtime.PermissionService.SetSessionUnrestrictedMode(sessionId, isEnabled: true);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the preflight tool and refresh its instruction context.",
            runtime.CurrentWorkspaceId);

        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        Assert.Equal(1, source.PreflightCount);
        Assert.Equal(0, source.ExecutionCount);
        Assert.True(source.PreflightAllowedOutsideConfiguredScope);
        Assert.Single(source.PreflightApprovedResourceClaims);
        Assert.Equal(["test-transient-outside-authority"], source.PreflightApprovedResourceCapabilities);
        Assert.True(source.ContextContributionCount >= 2);
        var execution = Assert.Single(runtime.Store.ListToolExecutions(sessionId));
        Assert.Equal(AgentToolExecutionStatus.Failed, execution.Status);
        Assert.Null(execution.StartedAtUtc);
        Assert.Equal(errorCode, execution.OutcomeCode);
    }

    [Fact]
    public async Task DispatchAwareTool_PreDispatchFailureNeverMarksLedgerStarted()
    {
        const string toolId = "dispatch_aware_failure";
        var provider = new ScriptedProvider((request, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{}"),
            2 => AssertErroredToolResultAndComplete(
                request,
                toolId,
                "call-1",
                "test-pre-dispatch-failure",
                "Connection failed before dispatch."),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new DispatchAwareToolSource(toolId, DispatchAwareToolBehavior.FailBeforeDispatch);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ObservedToolExecutions, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the dispatch-aware tool.",
            runtime.CurrentWorkspaceId);

        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        var execution = Assert.Single(runtime.Store.ListToolExecutions(sessionId));
        Assert.Equal(AgentToolExecutionStatus.Failed, execution.Status);
        Assert.Null(execution.StartedAtUtc);
    }

    [Fact]
    public async Task DispatchAwareTool_PreDispatchCallerCancellationRecoversAsDefinitiveFailure()
    {
        const string toolId = "dispatch_aware_cancellation";
        var provider = new ScriptedProvider((_, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{}"),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new DispatchAwareToolSource(toolId, DispatchAwareToolBehavior.CancelBeforeDispatch);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ObservedToolExecutions, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        using var cancellation = new CancellationTokenSource();

        var run = runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Cancel while connecting.",
            runtime.CurrentWorkspaceId,
            [],
            cancellation.Token);
        await source.ExecutionEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        var checkpoint = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AgentRunStatus.Interrupted, checkpoint.Status);
        var execution = Assert.Single(runtime.Store.ListToolExecutions(sessionId));
        Assert.Equal(AgentToolExecutionStatus.Failed, execution.Status);
        Assert.Null(execution.StartedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchAwareTool_AmbiguousOutcomeAfterDispatchPersistsStartedTransition(
        bool loseWorkerTransport)
    {
        const string toolId = "dispatch_aware_timeout";
        var provider = new ScriptedProvider((request, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{}"),
            2 => AssertAmbiguousToolResultAndComplete(request, toolId, "call-1"),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new DispatchAwareToolSource(
            toolId,
            loseWorkerTransport
                ? DispatchAwareToolBehavior.TransportLostAfterDispatch
                : DispatchAwareToolBehavior.AmbiguousAfterDispatch);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ObservedToolExecutions, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the remote mutation.",
            runtime.CurrentWorkspaceId);

        Assert.True(checkpoint.Status == AgentRunStatus.Completed,
            $"{checkpoint.Status}: {checkpoint.Summary}\n{runtime.ExtensionCatalog.LastInvocationFailure}");
        var execution = Assert.Single(runtime.Store.ListToolExecutions(sessionId));
        Assert.Equal(AgentToolExecutionStatus.Ambiguous, execution.Status);
        Assert.NotNull(execution.StartedAtUtc);
    }

    [Fact]
    public async Task DispatchAwareTool_UnexpectedPostDispatchFailureIsAmbiguous()
    {
        const string toolId = "dispatch_aware_unexpected_failure";
        var provider = new ScriptedProvider((request, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{}"),
            2 => AssertAmbiguousToolResultAndComplete(request, toolId, "call-1"),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new DispatchAwareToolSource(
            toolId,
            DispatchAwareToolBehavior.UnexpectedFailureAfterDispatch);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ObservedToolExecutions, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the remote mutation.",
            runtime.CurrentWorkspaceId);

        Assert.True(checkpoint.Status == AgentRunStatus.Completed,
            $"{checkpoint.Status}: {checkpoint.Summary}\n{runtime.ExtensionCatalog.LastInvocationFailure}");
        var execution = Assert.Single(runtime.Store.ListToolExecutions(sessionId));
        Assert.Equal(AgentToolExecutionStatus.Ambiguous, execution.Status);
        Assert.NotNull(execution.StartedAtUtc);
    }

    [Fact]
    public async Task DispatchAwareTool_ExplicitPostDispatchFailureRemainsDefinitive()
    {
        const string toolId = "dispatch_aware_definitive_failure";
        const string errorCode = "test-definitive-failure";
        var provider = new ScriptedProvider((request, requestIndex) => requestIndex switch
        {
            1 => ToolRequest("call-1", toolId, "{}"),
            2 => AssertErroredToolResultAndComplete(
                request,
                toolId,
                "call-1",
                errorCode,
                "The backend definitively rejected the request."),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
        });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new DispatchAwareToolSource(
            toolId,
            DispatchAwareToolBehavior.DefinitiveFailureAfterDispatch);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ObservedToolExecutions, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the remote mutation.",
            runtime.CurrentWorkspaceId);

        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        var execution = Assert.Single(runtime.Store.ListToolExecutions(sessionId));
        Assert.Equal(AgentToolExecutionStatus.Failed, execution.Status);
        Assert.NotNull(execution.StartedAtUtc);
        Assert.Equal(errorCode, execution.OutcomeCode);
    }

    [Fact]
    public async Task OutsideScopeApproval_PropagatesToPreflightAndExecution()
    {
        const string toolId = "outside_approved_tool";
        var provider = new ScriptedProvider(
            (request, requestIndex) => requestIndex switch
            {
                1 => ToolRequest("call-1", toolId, "{}"),
                2 => AssertAndComplete(request, toolId, "call-1"),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            });
        var events = new RecordingPackageEventLogger();
        using var runtime = AgentTestRuntime.CreateWithLogging(provider, events);
        var source = new PreflightPermissionedToolSource(toolId, deferInPreflight: false);
        var target = new ReleasingResourceAuthorityExecutionTarget { FailRelease = true };
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ExecutionTargets, target, "test.execution.target.package");
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        runtime.WorkspaceService.SavePrimaryExecutionBinding(runtime.CurrentWorkspaceId, target.Descriptor.TargetId);
        runtime.PermissionService.SetSessionUnrestrictedMode(sessionId, isEnabled: true);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the outside-scope tool.",
            runtime.CurrentWorkspaceId);

        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        Assert.Equal(1, source.PreflightCount);
        Assert.Equal(1, source.ExecutionCount);
        Assert.True(source.PreflightAllowedOutsideConfiguredScope);
        Assert.True(source.ExecutionAllowedOutsideConfiguredScope);
        Assert.Equal(["test-transient-outside-authority"], target.ReleasedCapabilities);
        Assert.Single(events.Events, e => e.EventName == "tool.authority.release_failed");
        var execution = Assert.Single(runtime.Store.ListToolExecutions(sessionId));
        Assert.Null(runtime.ToolService.GetPreparedResourceCapabilities(execution.ExecutionId));
        Assert.Equal(AgentToolExecutionStatus.Completed, execution.Status);
        Assert.NotNull(execution.StartedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguredScopeApproval_PropagatesResourceReferencesToPreflightAndExecution(bool ask)
    {
        const string toolId = "configured_scope_approved_tool";
        const string resourceReference = "configured-resource-lease";
        var provider = new ScriptedProvider(
            (request, requestIndex) => requestIndex switch
            {
                1 => ToolRequest("call-1", toolId, "{}"),
                2 => AssertAndComplete(request, toolId, "call-1"),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            });
        using var runtime = AgentTestRuntime.Create(provider);
        var source = new PreflightPermissionedToolSource(
            toolId,
            deferInPreflight: false,
            boundaryId: AgentPermissionBoundaryIds.ConfiguredScope,
            resourceReferences: [resourceReference]);
        var target = new ReleasingResourceAuthorityExecutionTarget();
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ExecutionTargets, target, "test.execution.target.package");
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        runtime.WorkspaceService.SavePrimaryExecutionBinding(runtime.CurrentWorkspaceId, target.Descriptor.TargetId);
        if (!ask) runtime.PermissionService.SetSessionUnrestrictedMode(sessionId, isEnabled: true);

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the configured-scope tool.",
            runtime.CurrentWorkspaceId);

        if (ask)
        {
            Assert.Equal(AgentRunStatus.WaitingForApproval, checkpoint.Status);
            Assert.Empty(target.ReleasedCapabilities);
            var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));
            checkpoint = Assert.IsType<AgentRunCheckpointRecord>(
                await runtime.RunCoordinator.ApprovePendingPermissionAsync(sessionId, pending.RequestId));
        }
        Assert.Equal(AgentRunStatus.Completed, checkpoint.Status);
        Assert.Equal([resourceReference], source.PreflightApprovedResourceReferences);
        Assert.Equal([resourceReference], source.ExecutionApprovedResourceReferences);
        Assert.Equal(["test-directory-lease"], source.PreflightApprovedResourceCapabilities);
        Assert.Equal(["test-directory-lease"], source.ExecutionApprovedResourceCapabilities);
        Assert.Equal(["test-directory-lease"], target.ReleasedCapabilities);
        Assert.False(source.PreflightAllowedOutsideConfiguredScope);
        Assert.False(source.ExecutionAllowedOutsideConfiguredScope);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("approve-displaced")]
    [InlineData("unexpected")]
    [InlineData("deny")]
    [InlineData("supersede")]
    [InlineData("supersede-after-commit")]
    [InlineData("rollback")]
    [InlineData("rollback-only")]
    [InlineData("stop")]
    [InlineData("stop-callback-failure")]
    [InlineData("stop-claimed")]
    [InlineData("delete")]
    [InlineData("retire")]
    public async Task ApprovedToolPreflight_DefersBeforePermissionExecutionStarts(string resolution)
    {
        const string toolId = "approved_preflight_deferred_tool";
        const string errorCode = "test-approved-preflight-deferred";
        var provider = new ScriptedProvider(
            (request, requestIndex) => requestIndex switch
            {
                1 => ToolRequest("call-1", toolId, "{}"),
                2 when resolution is "supersede" or "rollback" => Complete("New run only."),
                2 => AssertErroredToolResultAndComplete(
                    request,
                    toolId,
                    "call-1",
                    errorCode,
                    "No mutation was dispatched."),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            });
        using var runtime = AgentTestRuntime.Create(provider);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new PreflightPermissionedToolSource(
            toolId,
            deferInPreflight: true,
            deferredErrorCode: errorCode)
        {
            ReturnNewAuthorityOnApproval = resolution == "unexpected",
            DuringPreflight = resolution == "stop-claimed" ? () =>
            {
                entered.SetResult();
                return resume.Task;
            } : null,
        };
        var target = new ReleasingResourceAuthorityExecutionTarget();
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ExecutionTargets, target, "test.execution.target.package");
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, source);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, source);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        runtime.WorkspaceService.SavePrimaryExecutionBinding(runtime.CurrentWorkspaceId, target.Descriptor.TargetId);

        var waiting = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Run the approved preflight tool.",
            runtime.CurrentWorkspaceId);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        Assert.Empty(target.ReleasedCapabilities);
        Assert.Equal(["test-transient-outside-authority"], runtime.ToolService.GetPreparedResourceCapabilities(pending.ToolExecutionId!.Value));
        if (resolution is "approve" or "approve-displaced")
        {
            using var previous = new CancellationTokenSource();
            var oldId = Guid.NewGuid();
            var gateAvailable = false;
            using var callback = previous.Token.Register(() =>
            {
                using var cancel = new CancellationTokenSource();
                var entry = AgentSessionTransitionGate.Shared.EnterAsync(sessionId, cancel.Token);
                gateAvailable = entry.IsCompletedSuccessfully;
                if (!gateAvailable) cancel.Cancel();
                entry.GetAwaiter().GetResult().Dispose();
                throw new InvalidOperationException("Older segment failed during cancellation.");
            });
            if (resolution == "approve-displaced")
                Assert.True(runtime.ActiveRunRegistry.Activate(sessionId, new(oldId, pending.RunRevision - 1,
                    DateTimeOffset.UtcNow, runtime.CurrentProfileId, "Previous run.", previous)).IsAccepted);
            AgentRunCheckpointRecord? completed;
            try { completed = await runtime.RunCoordinator.ApprovePendingPermissionAsync(sessionId, pending.RequestId); }
            finally { runtime.ActiveRunRegistry.Complete(sessionId, oldId, pending.RunRevision - 1); }
            Assert.Equal(resolution == "approve-displaced", gateAvailable);
            Assert.False(runtime.ActiveRunRegistry.IsActive(sessionId));
            Assert.True(completed?.Status == AgentRunStatus.Completed, completed?.Summary ?? "No completed checkpoint returned.");
            Assert.Equal(1, source.PreflightCount);
            Assert.True(source.PreflightAllowedOutsideConfiguredScope);
            var persistedPermission = Assert.IsType<AgentPendingPermissionRequestRecord>(
                runtime.Store.GetPermissionRequest(sessionId, pending.RequestId));
            Assert.Equal(AgentPendingPermissionStatus.Failed, persistedPermission.Status);
            Assert.Null(persistedPermission.ExecutionStartedAtUtc);
            var execution = Assert.IsType<AgentToolExecutionRecord>(runtime.Store.GetToolExecution(pending.ToolExecutionId.Value));
            Assert.Equal(AgentToolExecutionStatus.Failed, execution.Status);
            Assert.Null(execution.StartedAtUtc);
            Assert.Equal(errorCode, execution.OutcomeCode);
        }
        else if (resolution == "stop-claimed")
        {
            var approval = runtime.RunCoordinator.ApprovePendingPermissionAsync(sessionId, pending.RequestId);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var stopped = await runtime.RunCoordinator.StopAsync(sessionId).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(AgentRunStatus.Stopped, stopped?.Status);
                Assert.Empty(target.ReleasedCapabilities);
                Assert.NotNull(runtime.ToolService.GetPreparedInvocation(pending.ToolExecutionId.Value));
            }
            finally
            {
                resume.TrySetResult();
            }
            await approval.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, source.PreflightCount);
        }
        else
        {
            if (resolution == "delete")
                await runtime.SessionService.DeleteSessionAsync(sessionId);
            else if (resolution == "unexpected")
                await runtime.RunCoordinator.ApprovePendingPermissionAsync(sessionId, pending.RequestId);
            else if (resolution == "deny")
                await runtime.RunCoordinator.DenyPendingPermissionAsync(sessionId, pending.RequestId);
            else if (resolution == "supersede")
                await runtime.RunCoordinator.QueueUserMessageAsync(
                    sessionId, runtime.CurrentProfileId, "Start a new run.", runtime.CurrentWorkspaceId);
            else if (resolution == "supersede-after-commit")
            {
                var failure = new InvalidOperationException("Lost the admission reply after commit.");
                runtime.Store.AfterUserTurnAdmissionCommit = () => throw failure;
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runtime.RunCoordinator.QueueUserMessageAsync(
                        sessionId, runtime.CurrentProfileId, "Committed replacement.", runtime.CurrentWorkspaceId)));
                Assert.Equal(waiting.RunRevision + 1, runtime.Store.GetLatestRun(sessionId)?.Key.RunRevision);
            }
            else if (resolution == "rollback")
                await runtime.RunCoordinator.RollbackAndQueueUserMessageAsync(
                    sessionId, pending.UserTurnId, runtime.CurrentProfileId, "Replace this turn.", runtime.CurrentWorkspaceId, []);
            else if (resolution == "rollback-only")
            {
                var rollback = await runtime.SessionService.RollbackTranscriptAsync(sessionId, pending.UserTurnId);
                Assert.Contains(pending.UserTurnId, rollback.DeletedTurnIds);
                Assert.Empty(runtime.PermissionService.ListPendingRequests(sessionId));
            }
            else if (resolution == "stop-callback-failure")
            {
                using var lifetime = new CancellationTokenSource();
                var failure = new InvalidOperationException("Callback failed after durable Stop.");
                using var callback = lifetime.Token.Register(() => throw failure);
                Assert.True(runtime.ActiveRunRegistry.Activate(sessionId, new(pending.RunId, pending.RunRevision,
                    DateTimeOffset.UtcNow, runtime.CurrentProfileId, pending.UserMessage, lifetime)).IsAccepted);
                try
                {
                    var error = await Assert.ThrowsAsync<AggregateException>(() => runtime.RunCoordinator.StopAsync(sessionId));
                    Assert.Same(failure, Assert.Single(error.InnerExceptions));
                    Assert.Equal(AgentRunStatus.Stopped, runtime.SessionService.GetLatestCheckpoint(sessionId)?.Status);
                }
                finally { runtime.ActiveRunRegistry.Complete(sessionId, pending.RunId, pending.RunRevision); }
            }
            else
            {
                var replacement = new ReleasingResourceAuthorityExecutionTarget();
                if (resolution == "retire")
                {
                    await runtime.ExtensionCatalog.RetireProviderAsync(target);
                    runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ExecutionTargets, replacement, "test.execution.target.package");
                }
                await runtime.RunCoordinator.StopAsync(sessionId);
                await runtime.RunCoordinator.StopAsync(sessionId);
                Assert.Empty(replacement.ReleasedCapabilities);
            }
            Assert.Equal(0, source.PreflightCount);
        }
        Assert.Null(runtime.ToolService.GetPreparedInvocation(pending.ToolExecutionId.Value));
        Assert.Null(runtime.ToolService.GetPreparedResourceCapabilities(pending.ToolExecutionId.Value));
        string[] released = resolution switch
        {
            "retire" => [],
            "unexpected" => ["unexpected-authority", "test-transient-outside-authority"],
            _ => ["test-transient-outside-authority"],
        };
        Assert.Equal(released, target.ReleasedCapabilities);
        Assert.Equal(0, source.ExecutionCount);
    }

    [Fact]
    public async Task ApprovePendingPermissionAsync_CommitsChildSuspensionAndPermissionOutcomeTogether()
    {
        const string toolId = "approval_child_tool";
        var provider = new ScriptedProvider(
            (_, requestIndex) => requestIndex == 1
                ? ToolRequest("call-1", toolId, "{}")
                : throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."));
        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId, waitsForChild: true);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, toolSource);
        var sessionId = await runtime.CreateSessionAsync(toolId);

        var waiting = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Start approved child work.",
            runtime.CurrentWorkspaceId);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));
        var suspended = await runtime.RunCoordinator.ApprovePendingPermissionAsync(
            sessionId,
            pending.RequestId);

        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        Assert.Equal(AgentRunStatus.WaitingForApproval, suspended?.Status);
        Assert.Equal(
            AgentPendingPermissionStatus.Executed,
            runtime.Store.GetPermissionRequest(sessionId, pending.RequestId)?.Status);
        var execution = Assert.IsType<AgentToolExecutionRecord>(
            runtime.Store.GetToolExecution(pending.ToolExecutionId!.Value));
        Assert.Equal(AgentToolExecutionStatus.Completed, execution.Status);
        Assert.Equal("child-suspension-durable", execution.OutcomeCode);
        Assert.IsType<AgentChildJoinRunSuspension>(runtime.Store.GetRun(pending.RunId)?.Suspension);
        Assert.Single(
            runtime.SessionService.ListTurns(sessionId).SelectMany(turn => turn.Items),
            item => item.ToolExecutionId == execution.ExecutionId
                    && item.Kind == AgentTurnItemKind.ToolResult);

        var recovered = new AgentLocalStore(new TestPackageContext(runtime.RootPath));
        Assert.Equal(
            AgentPendingPermissionStatus.Executed,
            recovered.GetPermissionRequest(sessionId, pending.RequestId)?.Status);
        Assert.Equal(AgentToolExecutionStatus.Completed, recovered.GetToolExecution(execution.ExecutionId)?.Status);
        Assert.IsType<AgentChildJoinRunSuspension>(recovered.GetRun(pending.RunId)?.Suspension);
    }

    [Fact]
    public async Task ApprovePendingPermissionAsync_RetainsUsageWithoutAnAgeOrCycleLimit()
    {
        const string toolId = "approval_tool";
        var provider = new ScriptedProvider(
            (_, requestIndex) => requestIndex == 1
                ? ToolRequest("call-1", toolId, "{\"path\":\"~\"}")
                : Complete("Approved work completed."));
        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, toolSource);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        var waiting = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.",
            runtime.CurrentWorkspaceId);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));

        using (var connection = new SqliteConnection($"Data Source={runtime.Store.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE AgentRuns SET StartedAtUtc = $started, ProviderCycleCount = 500, ToolCallCount = 1000 WHERE RunId = $run;";
            command.Parameters.AddWithValue("$started", DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));
            command.Parameters.AddWithValue("$run", pending.RunId.ToString());
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var completed = await runtime.RunCoordinator.ApprovePendingPermissionAsync(
            sessionId,
            pending.RequestId);

        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        Assert.Equal(AgentRunStatus.Completed, completed?.Status);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(1, toolSource.ExecutionCount);
        Assert.Equal(501, runtime.Store.GetRun(pending.RunId)?.ProviderCycleCount);
        Assert.Equal(1000, runtime.Store.GetRun(pending.RunId)?.ToolCallCount);
    }

    [Fact]
    public async Task ApprovePendingPermissionAsync_UsesCoreSessionProjection_WhenContinuingProvider()
    {
        const string toolId = "approval_tool";
        var provider = new ScriptedProvider(
            (request, requestIndex) =>
                requestIndex switch
                {
                    1 => ToolRequest("call-1", toolId, "{\"path\":\"~\"}"),
                    2 => AssertPermissionResumeContextAndComplete(request),
                    _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
                }
        );
        provider.UsageHandler = (_, requestIndex) => requestIndex == 1
            ? Usage(totalTokens: 200_000)
            : Usage(totalTokens: 1_000);

        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, toolSource);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        for (var index = 0; index < 40; index++)
        {
            var role = index % 2 == 0 ? AgentMessageRole.User : AgentMessageRole.Assistant;
            runtime.SessionService.AppendTextTurn(sessionId, role, $"approval-old-{index:000}");
        }

        var waitingCheckpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool with old context.",
            runtime.CurrentWorkspaceId
        );

        Assert.Equal(AgentRunStatus.WaitingForApproval, waitingCheckpoint.Status);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));
        var completedCheckpoint = await runtime.RunCoordinator.ApprovePendingPermissionAsync(sessionId, pending.RequestId);

        Assert.NotNull(completedCheckpoint);
        Assert.Equal(AgentRunStatus.Completed, completedCheckpoint!.Status);
    }

    [Fact]
    public async Task WorkspaceExecutionContext_RejectsStalePathSnapshot()
    {
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done")));
        await runtime.CreateSessionAsync("noop");
        var snapshot = Assert.IsType<AgentWorkspaceRecord>(
            runtime.WorkspaceService.GetWorkspace(runtime.CurrentWorkspaceId));
        Assert.True(runtime.ToolService.IsCurrentWorkspaceExecutionContext(
            snapshot,
            executionBinding: null));
        var workspacePath = Path.Combine(runtime.RootPath, "workspace");
        Directory.CreateDirectory(workspacePath);

        runtime.WorkspaceService.SaveWorkspacePaths(
            runtime.CurrentWorkspaceId,
            [
                new AgentWorkspacePathRecord(
                    Guid.NewGuid().ToString("N"),
                    runtime.CurrentWorkspaceId,
                    workspacePath,
                    IsDefault: true,
                    SortOrder: 0,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        Assert.False(runtime.ToolService.IsCurrentWorkspaceExecutionContext(
            snapshot,
            executionBinding: null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolExecution_RechecksWorkspaceAfterAwaitedReadiness(bool changeAgentFile)
    {
        const string toolId = "blocking_readiness";
        var tool = new BlockingReadinessTool(toolId);
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done")),
            tool);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        var profileId = runtime.CurrentProfileId;
        var root = Directory.CreateDirectory(Path.Combine(runtime.RootPath, "checkout")).FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        if (changeAgentFile)
        {
            runtime.WorkspaceService.SaveWorkspacePaths(runtime.CurrentWorkspaceId,
                [new("checkout", runtime.CurrentWorkspaceId, root, true, 0, default, default)]);
            var created = await runtime.ProfileService.CreateWorkspaceProfileAsync(runtime.CurrentWorkspaceId);
            profileId = created.ProfileId;
            runtime.ProfileService.SaveProfile(WorkspaceProfileId.ForEdit(created), "Reviewer", null, null, null, null, null, null,
                [new(AgentProfileSelectableCapabilityKinds.Tool, toolId, "installed-packages")]);
            sessionId = runtime.SessionService.CreateSession("Review", profileId: profileId, workspaceId: runtime.CurrentWorkspaceId).SessionId;
        }
        var workspace = Assert.IsType<AgentWorkspaceRecord>(
            runtime.WorkspaceService.GetWorkspace(runtime.CurrentWorkspaceId));

        var execution = runtime.ToolService.ExecuteAsync(
            toolId,
            "{}",
            sessionId,
            profileId,
            workspace);
        await tool.ReadinessEntered.WaitAsync(TimeSpan.FromSeconds(10));
        if (changeAgentFile)
            await File.AppendAllTextAsync(Assert.Single(Directory.GetFiles(Path.Combine(root, ".sunder", "agents"))), "\n");
        else
            runtime.WorkspaceService.SaveWorkspacePaths(runtime.CurrentWorkspaceId,
                [new("changed", runtime.CurrentWorkspaceId, root, true, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        tool.ReleaseReadiness();

        var result = await execution;

        Assert.True(result.IsError);
        Assert.Equal(AgentToolSecurityErrorCodes.PermissionContextChanged, result.ErrorCode);
        Assert.Equal(0, tool.ExecutionCount);
    }

    [Fact]
    public async Task ToolDispatch_StartsAtomicallyBeforeConcurrentWorkspaceMutation()
    {
        const string toolId = "workspace_dispatch_fence";
        var tool = new WorkspaceDispatchFenceTool(toolId);
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done")),
            tool);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        var workspace = Assert.IsType<AgentWorkspaceRecord>(
            runtime.WorkspaceService.GetWorkspace(runtime.CurrentWorkspaceId));
        var changedPath = Path.Combine(runtime.RootPath, "changed-workspace");
        Directory.CreateDirectory(changedPath);
        tool.ConfigureMutation(() => runtime.WorkspaceService.SaveWorkspacePaths(
            runtime.CurrentWorkspaceId,
            [
                new AgentWorkspacePathRecord(
                    Guid.NewGuid().ToString("N"),
                    runtime.CurrentWorkspaceId,
                    changedPath,
                    IsDefault: true,
                    SortOrder: 0,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]));

        var result = await runtime.ToolService.ExecuteAsync(
            toolId,
            "{}",
            sessionId,
            runtime.CurrentProfileId,
            workspace);
        await Assert.IsType<Task>(tool.MutationTask);

        Assert.False(result.IsError, result.Summary);
        Assert.Equal(1, tool.ExecutionCount);
        Assert.False(runtime.ToolService.IsCurrentWorkspaceExecutionContext(
            workspace,
            executionBinding: null));
    }

    [Fact]
    public async Task PendingPermissionRequestsForSessionTree_IncludesChildRequests()
    {
        const string toolId = "approval_tool";

        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done"))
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

        runtime.PermissionService.SavePendingRequest(
            new AgentPendingPermissionRequestRecord(
                "request-1",
                childSession.SessionId,
                Guid.NewGuid(),
                1,
                runtime.CurrentProfileId,
                Guid.NewGuid(),
                "parent task",
                "call-1",
                PermissionedToolSource.ActionIdForTests,
                PermissionedToolSource.BoundaryIdForTests,
                "Execute approval tool",
                toolId,
                "{}",
                null,
                null,
                runtime.CurrentWorkspaceId,
                null,
                null,
                null,
                true,
                DateTimeOffset.UtcNow,
                childSession.ParentSessionId,
                childSession.RootSessionId
            )
        );

        var pending = runtime.PermissionService.ListPendingRequestsForSessionTree(parentSessionId);

        var request = Assert.Single(pending);
        Assert.Equal(childSession.SessionId, request.SessionId);
        var other = runtime.WorkspaceService.CreateWorkspace("Other");
        var unrelated = runtime.SessionService.CreateSession("Unrelated", workspaceId: other.WorkspaceId);
        // A stale root/parent hint on a pending request cannot move that
        // request to another workspace or delete it with the hinted parent.
        runtime.PermissionService.SavePendingRequest(request with
        {
            RequestId = "other-request", SessionId = unrelated.SessionId, WorkspaceId = other.WorkspaceId,
        });
        Assert.Equal(childSession.SessionId,
            Assert.Single(runtime.PermissionService.ListPendingRequestsForSessionTree(parentSessionId)).SessionId);
        runtime.Store.DeleteSessionTree(parentSessionId);
        Assert.Equal("other-request", Assert.Single(runtime.PermissionService.ListPendingRequests(unrelated.SessionId)).RequestId);
    }

    [Fact]
    public async Task PermissionEvaluation_InheritsSessionApprovalFromParentSession()
    {
        const string toolId = "approval_tool";

        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, requestIndex) => requestIndex switch
            {
                1 => ToolRequest("approval-call", toolId, "{}"),
                2 => Complete("done"),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            })
        );
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(
            RegressionTestBindings.ToolSources,
            toolSource
        );
        runtime.ExtensionCatalog.AddProvider(
            RegressionTestBindings.PermissionSurfaces,
            toolSource
        );
        var parentSessionId = await runtime.CreateSessionAsync(toolId);
        var waiting = await runtime.RunCoordinator.QueueUserMessageAsync(
            parentSessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.",
            runtime.CurrentWorkspaceId
        );
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(parentSessionId));
        var completed = await runtime.RunCoordinator.ApprovePendingPermissionAsync(
            parentSessionId,
            pending.RequestId,
            approveForSession: true,
            CancellationToken.None
        );
        Assert.Equal(AgentRunStatus.Completed, completed?.Status);
        Assert.Single(runtime.Store.ListSessionPermissionApprovals(parentSessionId));

        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        var childSession = runtime.SessionService.CreateSession(
            "Child Session",
            parentSessionId: parentSessionId,
            rootSessionId: parentSession.RootSessionId ?? parentSession.SessionId,
            profileId: runtime.CurrentProfileId,
            agentKind: "subagent"
        );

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
        Assert.Equal(AgentPermissionDecisionSource.SessionApproval, evaluation.Source);
        Assert.Equal(parentSessionId, evaluation.SourceSessionId);
        Assert.Contains("session-scoped approval", evaluation.Reason, StringComparison.Ordinal);
        var other = runtime.WorkspaceService.CreateWorkspace("Other");
        runtime.Store.UpdateSession(childSession with { WorkspaceId = other.WorkspaceId });
        var separate = await runtime.PermissionService.EvaluateAsync(childSession.SessionId,
            new AgentPermissionRequest(PermissionedToolSource.ActionIdForTests,
                PermissionedToolSource.BoundaryIdForTests, "Execute approval tool"));
        Assert.Equal(AgentPermissionDecision.Ask, separate.Decision);
    }

    [Fact]
    public async Task StopAsync_ClearsPendingPermissionRequestsForStoppedSubsessions()
    {
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done"))
        );
        var parentSessionId = await runtime.CreateSessionAsync("approval_tool");
        var parentSession = runtime.SessionService.GetSession(parentSessionId)!;
        var childSession = runtime.SessionService.CreateSession(
            "Child Session",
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
            AgentRunStatus.WaitingForApproval,
            "Child waiting."
        );
        runtime.PermissionService.SavePendingRequest(
            new AgentPendingPermissionRequestRecord(
                "request-1",
                childSession.SessionId,
                Guid.NewGuid(),
                1,
                runtime.CurrentProfileId,
                Guid.NewGuid(),
                "Use the approval tool.",
                "call-1",
                "approval_action",
                "approval_boundary",
                "Approve child tool use.",
                "approval_tool",
                "{}",
                null,
                null,
                runtime.CurrentWorkspaceId,
                null,
                null,
                null,
                true,
                DateTimeOffset.UtcNow,
                childSession.ParentSessionId,
                childSession.RootSessionId
            )
        );
        var observedPendingCounts = new List<int>();
        runtime.SessionService.SessionChanged += changedSessionId =>
        {
            if (changedSessionId == childSession.SessionId)
            {
                observedPendingCounts.Add(
                    runtime.PermissionService.ListPendingRequests(changedSessionId).Count);
            }
        };

        await runtime.RunCoordinator.StopAsync(parentSessionId);

        Assert.Empty(runtime.PermissionService.ListPendingRequests(childSession.SessionId));
        Assert.Contains(1, observedPendingCounts);
        Assert.Equal(0, observedPendingCounts[^1]);
        Assert.Equal(
            AgentRunStatus.Stopped,
            runtime.SessionService.GetLatestCheckpoint(childSession.SessionId)!.Status
        );
    }

    [Fact]
    public async Task DenyPendingPermission_AppendsErrorToolResultAndAllowsNextMessage()
    {
        const string toolId = "approval_tool";

        var provider = new ScriptedProvider(
            (request, requestIndex) =>
                requestIndex switch
                {
                    1 => ToolRequest("call-1", toolId, "{\"path\":\"~\"}"),
                    2 => AssertDeniedToolResultAndComplete(request, toolId, "call-1"),
                    _ => throw new Xunit.Sdk.XunitException(
                        $"Unexpected provider request {requestIndex}."
                    ),
                }
        );

        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(
            RegressionTestBindings.PermissionSurfaces,
            toolSource
        );
        var sessionId = await runtime.CreateSessionAsync(toolId);

        var waitingCheckpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.",
            runtime.CurrentWorkspaceId
        );

        Assert.Equal(AgentRunStatus.WaitingForApproval, waitingCheckpoint.Status);
        var pending = Assert.Single(runtime.PermissionService.ListPendingRequests(sessionId));

        var deniedCheckpoint = await runtime.RunCoordinator.DenyPendingPermissionAsync(
            sessionId,
            pending.RequestId
        );

        Assert.NotNull(deniedCheckpoint);
        Assert.Equal(AgentRunStatus.Stopped, deniedCheckpoint!.Status);
        Assert.Empty(runtime.PermissionService.ListPendingRequests(sessionId));
        Assert.Equal(0, toolSource.ExecutionCount);
        Assert.Contains(
            runtime.SessionService.ListTurns(sessionId),
            turn =>
                turn.Kind == AgentTurnKind.ToolResult
                && turn.Items.Any(item =>
                    item.Kind == AgentTurnItemKind.ToolResult
                    && item.CallId == "call-1"
                    && item.ToolId == toolId
                    && item.IsError
                    && item.ErrorCode == "permission-denied"
                )
        );

        var completedCheckpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Now write a calm poem.",
            runtime.CurrentWorkspaceId
        );

        Assert.Equal(AgentRunStatus.Completed, completedCheckpoint.Status);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(0, toolSource.ExecutionCount);
    }

    [Fact]
    public async Task DenyPendingPermission_PublishesCompletionBeforeToolResult()
    {
        using var runtime = AgentTestRuntime.Create(
            new ScriptedProvider((_, _) => Complete("done")));
        var sessionId = await runtime.CreateSessionAsync("approval_tool");
        var run = runtime.Store.ReserveRun(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.");
        var lease = new AgentDurableRunLease(run);
        Assert.NotNull(runtime.SessionService.TryTransitionRun(
            lease,
            AgentRunStatus.Running,
            "Running."));
        var streamingTurn = runtime.SessionService.AppendTextTurn(
            lease,
            AgentMessageRole.Assistant,
            "partial preamble");
        var request = new AgentPendingPermissionRequestRecord(
            Guid.NewGuid().ToString("N"),
            sessionId,
            run.Key.RunId,
            run.Key.RunRevision,
            runtime.CurrentProfileId,
            Guid.NewGuid(),
            "Use the approval tool.",
            "call-1",
            "approval_action",
            "approval_boundary",
            "Approve tool use.",
            "approval_tool",
            "{}",
            null,
            null,
            runtime.CurrentWorkspaceId,
            null,
            null,
            null,
            true,
            DateTimeOffset.UtcNow,
            ExecutionFingerprint: new string('a', 64));
        Assert.NotNull(runtime.SessionService.SavePendingPermissionRequestAndSuspendRun(request, lease));
        var mutations = new List<AgentTurnMutation>();
        runtime.SessionService.TurnMutated += mutation =>
        {
            mutations.Add(mutation);
            if (mutation.Kind == AgentTurnMutationKind.Complete)
            {
                runtime.SessionService.AppendTextTurn(
                    sessionId,
                    AgentMessageRole.User,
                    "reentrant message");
            }
        };

        var checkpoint = await runtime.RunCoordinator.DenyPendingPermissionAsync(
            sessionId,
            request.RequestId);

        Assert.Equal(AgentRunStatus.Stopped, checkpoint?.Status);
        Assert.Equal(
            [
                AgentTurnMutationKind.Complete,
                AgentTurnMutationKind.Add,
                AgentTurnMutationKind.Add,
            ],
            mutations.Select(mutation => mutation.Kind));
        Assert.Equal(streamingTurn.TurnId, mutations[0].TurnId);
        Assert.False(Assert.IsType<AgentTurnRecord>(runtime.Store.GetTurn(streamingTurn.TurnId)).IsStreaming);
        Assert.Equal(AgentTurnKind.ToolResult, mutations[1].Turn?.Kind);
        Assert.Equal(AgentTurnKind.Message, mutations[2].Turn?.Kind);
    }

    [Fact]
    public async Task QueueUserMessageAsync_DropsHistoricalToolCallWithoutResult()
    {
        const string toolId = "fetch_page";
        const string orphanCallId = "orphan-call";

        var provider = new ScriptedProvider(
            (request, requestIndex) =>
            {
                Assert.Equal(1, requestIndex);
                Assert.DoesNotContain(
                    request.Turns,
                    turn =>
                        turn.Kind == AgentTurnKind.ToolCall
                        && turn.Items.Any(item =>
                            item.Kind == AgentTurnItemKind.ToolCall && item.CallId == orphanCallId
                        )
                );
                AssertNoUnpairedToolItems(request);
                return Complete("done");
            }
        );

        using var runtime = AgentTestRuntime.Create(provider, new TestTool(toolId));
        var sessionId = await runtime.CreateSessionAsync(toolId);
        runtime.SessionService.AppendTextTurn(sessionId, AgentMessageRole.User, "older request");
        runtime.SessionService.AppendToolCallTurn(
            sessionId,
            AgentMessageRole.Assistant,
            orphanCallId,
            toolId,
            "{\"url\":\"https://example.com\"}"
        );

        var checkpoint = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Continue without the old tool call.",
            runtime.CurrentWorkspaceId
        );

        Assert.True(
            checkpoint.Status == AgentRunStatus.Completed,
            checkpoint.Summary ?? checkpoint.Status.ToString());
    }

    [Theory]
    [InlineData(5000, 5000)]
    [InlineData(null, 15000)]
    public void ResolveEffectiveTimeoutMilliseconds_UsesConfiguredOrFiniteDefaultTimeout(
        int? serverTimeoutMilliseconds,
        int? expectedTimeoutMilliseconds
    )
    {
        var resolvedTimeout = McpTimeoutResolver.ResolveEffectiveTimeoutMilliseconds(
            serverTimeoutMilliseconds
        );

        Assert.Equal(expectedTimeoutMilliseconds, resolvedTimeout);
    }

    [Fact]
    public async Task AgentPermissionPanelState_DenyActionRefreshesRequestsAndRunState()
    {
        const string toolId = "approval_tool";
        var provider = new ScriptedProvider(
            (request, requestIndex) => requestIndex switch
            {
                1 => ToolRequest("permission-call", toolId, "{\"path\":\"~\"}"),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request {requestIndex}."),
            }
        );
        using var runtime = AgentTestRuntime.Create(provider);
        var toolSource = new PermissionedToolSource(toolId);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.ToolSources, toolSource);
        runtime.ExtensionCatalog.AddProvider(RegressionTestBindings.PermissionSurfaces, toolSource);
        var sessionId = await runtime.CreateSessionAsync(toolId);
        var waiting = await runtime.RunCoordinator.QueueUserMessageAsync(
            sessionId,
            runtime.CurrentProfileId,
            "Use the approval tool.",
            runtime.CurrentWorkspaceId
        );
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);

        using var viewModel = RegressionTestAppViews.Chat(
            runtime.ProfileService,
            runtime.WorkspaceService,
            runtime.SessionService,
            runtime.PermissionService,
            runtime.RunCoordinator
        );
        await viewModel.InitializeAsync();
        var request = Assert.Single(viewModel.PendingPermissionRequests);

        await viewModel.DenyPermissionCommand.ExecuteAsync(request);

        Assert.Empty(viewModel.PendingPermissionRequests);
        Assert.False(viewModel.HasPendingPermissionRequests);
        Assert.Equal(
            AgentRunStatus.Stopped,
            runtime.SessionService.GetLatestCheckpoint(sessionId)?.Status
        );
    }
}
