using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Services.BehaviorLoops;
using Sunder.Package.Agent.Storage;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentToolImageTests
{
    private const string Browser = "younics.ai.agent.tools.browser";
    private static byte[] Png => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGO4I2fzHwAFRgI258Nk7wAAAABJRU5ErkJggg==");
    private static AgentToolResult Image(byte[]? bytes = null, string? digest = null)
    {
        bytes ??= Png;
        return new("maker_screenshot", "Package screenshot", "Image", StructuredPayloadJson: JsonSerializer.Serialize(new
        { type = "sunder.tool-image.v1", mediaType = "image/png", sha256 = digest ?? Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes }));
    }

    [Fact]
    public async Task AdoptedImageIsSessionCallOwnedDurableAndRetainedUntilSessionCleanup()
    {
        using var scope = RegressionTestPackageScope.Create();
        var attachments = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Tool images");
        var session = sessions.CreateSession("Tool images", workspaceId: workspace.WorkspaceId);
        var context = new AgentToolExecutionContext(session.SessionId, RunId: Guid.NewGuid(), RunRevision: 1, ToolCallId: "capture-1");
        var adopted = await tools.AdoptToolImageAsync(Image(), context, default);
        var metadata = Assert.IsType<AgentAttachmentMetadata>(AgentToolService.ReadStoredToolImage(adopted.StructuredPayloadJson));
        Assert.StartsWith(session.SessionId.ToString("N") + "/" + AgentToolService.ToolImageOwner(context.RunId!.Value, context.ToolCallId!).ToString("N") + "/", metadata.StorageRelativePath);
        Assert.DoesNotContain(Convert.ToBase64String(Png), adopted.StructuredPayloadJson);
        sessions.AppendToolResultTurn(session.SessionId, "capture-1", adopted.ToolId, "{}", adopted.Content, adopted.Summary,
            adopted.StructuredPayloadJson, null, false, false, null, null);
        // Ordinary tool JSON is not host attachment metadata, even if its fields
        // resemble a legacy attachment. Only adopted image envelopes can retain it.
        sessions.AppendToolResultTurn(session.SessionId, "foreign-path", "ordinary.tool", "{}", "Original tool output", null,
            "{\"StorageRelativePath\":\"unowned/package-view.png\"}", null, false, false, null, null);
        var reopened = new AgentAttachmentService(scope.Context);
        Assert.Equal(Png, await reopened.ReadAttachmentBytesAsync(metadata));
        Assert.Equal(metadata.StorageRelativePath, Assert.Single(new AgentLocalStore(scope.Context).ListReferencedAttachmentPaths()));
        Assert.Equal(0, reopened.CleanupOrphans(store.ListReferencedAttachmentPaths(), DateTimeOffset.MaxValue));
        reopened.DeleteSessionData(session.SessionId);
        await Assert.ThrowsAsync<FileNotFoundException>(() => reopened.ReadAttachmentBytesAsync(metadata));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("dimensions")]
    [InlineData("checksum")]
    [InlineData("truncated")]
    [InlineData("forged-storage")]
    public async Task InvalidImagesCannotCreateHostAttachmentAuthority(string failure)
    {
        using var scope = RegressionTestPackageScope.Create();
        var attachments = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        var bytes = Png;
        if (failure == "dimensions") BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), 2049);
        if (failure == "checksum") bytes[48] ^= 1;
        if (failure == "truncated") bytes = bytes[..33];
        var result = failure == "forged-storage" ? Image() with { StructuredPayloadJson = "{\"type\":\"sunder.stored-tool-image.v1\",\"attachment\":{}}" }
            : Image(bytes, failure == "hash" ? new('0', 64) : null);
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.AdoptToolImageAsync(result, new(Guid.NewGuid(), RunId: Guid.NewGuid(), ToolCallId: "capture"), default));
        Assert.Equal(0, attachments.CleanupOrphans(new HashSet<string>(), DateTimeOffset.MaxValue));
    }

    [Fact]
    public async Task PromptIncludesOnlyNewestCurrentRunImageAndKeepsBytesInTypedContent()
    {
        using var scope = RegressionTestPackageScope.Create();
        var attachments = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Image prompt");
        var session = sessions.CreateSession("Image prompt", workspaceId: workspace.WorkspaceId);
        var runId = Guid.NewGuid();
        var user = sessions.AppendUserTurn(session.SessionId, AgentMessageRole.User, "Inspect this view", []);
        List<AgentTurnRecord> turns = [user];
        for (var index = 0; index < 2; index++)
        {
            var call = "capture-" + index;
            var result = await tools.AdoptToolImageAsync(Image(), new(session.SessionId, RunId: runId, RunRevision: 1, ToolCallId: call), default);
            turns.Add(sessions.AppendToolCallTurn(session.SessionId, AgentMessageRole.Assistant, call, result.ToolId, "{}") with { RunId = runId, RunRevision = 1 });
            turns.Add(sessions.AppendToolResultTurn(session.SessionId, call, result.ToolId, "{}", result.Content, result.Summary,
                result.StructuredPayloadJson, null, false, false, null, null) with { RunId = runId, RunRevision = 1 });
        }
        var pipeline = new AgentPromptPreparationPipeline(new AgentSystemPromptComposer(null!), attachments);
        var capabilities = new AgentProviderRunCapabilities(true, true, true, "fixture", SupportsImageInput: true);
        var messages = await pipeline.BuildPromptMessagesAsync(turns, user.TurnId, false, false, capabilities, default, runId, 1);
        var imageResult = Assert.Single(messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>(), result => result.Result is IEnumerable<AIContent>);
        Assert.Equal("capture-1", imageResult.CallId);
        var content = AgentChatMapper.FromContent(imageResult);
        Assert.Equal("tool-result", content.Kind);
        Assert.NotNull(content.Content);
        Assert.DoesNotContain(Convert.ToBase64String(Png), JsonSerializer.Serialize(content.Json));
        await using (content.Content!)
        {
            await using var stream = await content.Content!.OpenReadAsync();
            using var bytes = new MemoryStream(); await stream.CopyToAsync(bytes);
            Assert.Equal(Png, bytes.ToArray());
        }
        var imageTurn = turns.Last(turn => turn.Kind == AgentTurnKind.ToolResult);
        var imageItem = Assert.Single(imageTurn.Items);
        var metadata = AgentToolService.ReadStoredToolImage(imageItem.StructuredPayloadJson)!;
        var foreignItem = imageItem with { StructuredPayloadJson = JsonSerializer.Serialize(new { type = AgentToolService.StoredToolImageType,
            attachment = metadata with { StorageRelativePath = Guid.NewGuid().ToString("N") + "/foreign/image.png" } }) };
        var foreignTurns = turns.Select(turn => turn.TurnId == imageTurn.TurnId ? turn with { Items = [foreignItem] } : turn).ToArray();
        var foreignMessages = await pipeline.BuildPromptMessagesAsync(foreignTurns, user.TurnId, false, false, capabilities, default, runId, 1);
        Assert.DoesNotContain(foreignMessages.SelectMany(message => message.Contents).OfType<FunctionResultContent>(), result => result.Result is IEnumerable<AIContent>);
        await File.AppendAllTextAsync(attachments.GetAttachmentContentPath(metadata), "corrupt");
        var corruptMessages = await pipeline.BuildPromptMessagesAsync(turns, user.TurnId, false, false, capabilities, default, runId, 1);
        var corruptResult = corruptMessages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single(result => result.CallId == "capture-1");
        Assert.Contains("Image unavailable", Assert.IsType<string>(corruptResult.Result));
        var nextUser = sessions.AppendUserTurn(session.SessionId, AgentMessageRole.User, "Next run", []);
        turns.Add(nextUser);
        var nextMessages = await pipeline.BuildPromptMessagesAsync(turns, nextUser.TurnId, false, false, capabilities, default, Guid.NewGuid(), 2);
        Assert.DoesNotContain(nextMessages.SelectMany(message => message.Contents).OfType<FunctionResultContent>(), result => result.Result is IEnumerable<AIContent>);
        var unsupported = await pipeline.BuildPromptMessagesAsync(turns, user.TurnId, false, false, capabilities with { SupportsImageInput = false }, default, runId, 1);
        Assert.DoesNotContain(unsupported.SelectMany(message => message.Contents).OfType<FunctionResultContent>(), result => result.Result is IEnumerable<AIContent>);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PdfToolResultUsesPdfCapabilityAndCarriesTheOriginalBytes(bool pdfCapable, bool imageCapable)
    {
        using var scope = RegressionTestPackageScope.Create();
        var attachments = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        using var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Document workspace");
        var session = sessions.CreateSession("Report", workspaceId: workspace.WorkspaceId);
        var run = Guid.NewGuid();
        var user = sessions.AppendUserTurn(session.SessionId, AgentMessageRole.User, "Read the report", []);
        var bytes = "%PDF-1.7\nfixture\n%%EOF\n"u8.ToArray();
        var payload = Sunder.Package.Agent.Protocol.AgentToolMedia.Encode("application/pdf", bytes, JsonSerializer.SerializeToElement(new { pages = 1 }));
        var adopted = await tools.AdoptToolImageAsync(new("read", "Read report", "Report from read", payload),
            new(session.SessionId, RunId: run, RunRevision: 1, ToolCallId: "read1"), default);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), adopted.StructuredPayloadJson);
        var call = sessions.AppendToolCallTurn(session.SessionId, AgentMessageRole.Assistant, "read1", "read", "{}") with { RunId = run, RunRevision = 1 };
        var result = sessions.AppendToolResultTurn(session.SessionId, "read1", "read", "{}", adopted.Content, adopted.Summary,
            adopted.StructuredPayloadJson, null, false, false, null, null) with { RunId = run, RunRevision = 1 };
        var pipeline = new AgentPromptPreparationPipeline(new AgentSystemPromptComposer(null!), attachments);
        var messages = await pipeline.BuildPromptMessagesAsync([user, call, result], user.TurnId, false, false,
            new(true, true, true, "fixture", SupportsImageInput: imageCapable, SupportsPdfInput: pdfCapable), default, run, 1);
        var tool = Assert.Single(messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        if (pdfCapable)
        {
            var wire = AgentChatMapper.FromContent(tool);
            Assert.True(wire.Json.TryGetValue(out var caption));
            Assert.Contains("Report from read", caption.GetString());
            Assert.Contains("\"pages\":1", caption.GetString());
            await using var content = wire.Content!;
            Assert.Equal("application/pdf", content.MediaType);
            await using var stream = await content.OpenReadAsync();
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        else
        {
            Assert.Contains("PDF not included", Assert.IsType<string>(tool.Result));
        }
        Assert.Single(store.ListReferencedAttachmentPaths());
    }

    [Fact]
    public async Task BrowserRecyclesFramesBeyondTheDiskQuotaAndKeepsShortNotesForContinuity()
    {
        using var scope = RegressionTestPackageScope.Create();
        var attachments = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        using var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Browser");
        var session = sessions.CreateSession("Board", workspaceId: workspace.WorkspaceId).SessionId;
        var admitted = store.AdmitUserTurn(new(Guid.NewGuid(), session, "profile", workspace.WorkspaceId, "Play",
            AgentRunAdmissionKind.Normal, null, new string('a', 64), []));
        var lease = new AgentDurableRunLease(admitted.Run);
        Assert.NotNull(sessions.TryBeginAdmittedRunExecution(lease, "Running"));
        var run = lease.Key.RunId;
        var user = admitted.UserTurn!;
        var image = Image() with { ToolId = "browser", Summary = "Captured the visible browser tab" };
        var context = new AgentToolExecutionContext(session, RunId: run, RunRevision: lease.Key.RunRevision, ToolCallId: "initial");
        // A matching name from another package must still take the ordinary attachment path.
        var other = await tools.AdoptToolImageAsync(image, context, default, "other.tools");
        var original = Assert.IsType<AgentAttachmentMetadata>(AgentToolService.ReadStoredToolImage(other.StructuredPayloadJson));
        const string arguments = """{"action":"screenshot"}""";
        var fingerprint = AgentToolInvocationFingerprint.Create("browser", arguments);
        for (var index = 1; index <= 70; index++)
        {
            var call = $"shot-{index}";
            var preparation = new AgentToolExecutionPreparation(new(call, "browser", arguments), true, fingerprint, Browser);
            var execution = Assert.Single(sessions.PrepareToolExecutions(lease, [preparation])).Execution;
            sessions.StartToolExecution(lease, execution.ExecutionId, fingerprint);
            var result = await tools.AdoptToolImageAsync(image with { Content = $"Last page read: score {index}." },
                context with { ToolCallId = call }, default, Browser);
            sessions.CompleteToolExecution(lease, execution.ExecutionId, AgentToolExecutionStatus.Completed, result, "completed");
        }

        var turns = store.ListTurns(session).ToArray();
        Assert.Empty(store.ListReferencedAttachmentPaths());
        Assert.Equal(Png, await attachments.ReadAttachmentBytesAsync(original));
        Assert.Equal(Browser, Assert.Single(turns[^1].Items).ToolOwnerPackageId);
        var caps = new AgentProviderRunCapabilities(true, true, true, "fixture", SupportsImageInput: true);
        async Task<FunctionResultContent[]> Prompt(AgentAttachmentService source, IReadOnlyList<AgentTurnRecord> history,
            bool vision = true, long? revision = null)
        {
            var pipeline = new AgentPromptPreparationPipeline(new AgentSystemPromptComposer(null!), source);
            var messages = await pipeline.BuildPromptMessagesAsync(history, user.TurnId, false, false,
                caps with { SupportsImageInput = vision }, default, run, revision ?? lease.Key.RunRevision);
            return messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
        }

        var results = await Prompt(attachments, turns);
        Assert.Equal(70, results.Length);
        Assert.All(results[..^1], result =>
        {
            var text = Assert.IsType<string>(result.Result);
            Assert.Contains("score ", text);
            Assert.Contains("Untrusted tool output", text);
            Assert.DoesNotContain("sunder.browser-frame", text);
        });
        var last = Assert.IsAssignableFrom<IEnumerable<AIContent>>(results[^1].Result);
        Assert.Equal(Png, Assert.Single(last.OfType<DataContent>()).Data.ToArray());
        Assert.Contains("score 70.", Assert.Single(last.OfType<TextContent>()).Text);
        Assert.DoesNotContain(Convert.ToBase64String(Png), JsonSerializer.Serialize(turns));
        // Project earlier prefixes as if returning to those points in time.
        Assert.IsAssignableFrom<IEnumerable<AIContent>>((await Prompt(attachments, turns[..^6]))[^1].Result);
        Assert.IsType<string>((await Prompt(attachments, turns[..^8]))[^1].Result);
        // Summarize the prefix through capture 69 and force reduction of the remaining prompt.
        var compacted = await new AgentSessionContextProjectionService(sessions).BuildProjectionAsync(
            session, user.TurnId, caps, new("profile", "Test", null, null, null, null, null, null, default, default),
            run, lease.Key.RunRevision, int.MaxValue, default, minimumOmittedTurnCount: turns.Length - 2, compactContext: true);
        Assert.Contains("score 69.", compacted.ContextCheckpoint!.SummaryText);
        Assert.DoesNotContain("sunder.browser-frame", compacted.ContextCheckpoint.SummaryText);
        Assert.Equal("Play", Assert.Single(compacted.PromptTurns[0].Items).TextContent);
        var remaining = Assert.Single(await Prompt(attachments, compacted.PromptTurns));
        Assert.Equal("shot-70", remaining.CallId);
        Assert.IsAssignableFrom<IEnumerable<AIContent>>(remaining.Result);
        Assert.IsType<string>((await Prompt(attachments, turns, vision: false))[^1].Result);
        Assert.IsType<string>((await Prompt(attachments, turns.Select(t => t with { RunRevision = 2 }).ToArray(), revision: 2))[^1].Result);
        Assert.IsType<string>((await Prompt(attachments, turns.Select(t => t with { SessionId = Guid.Empty }).ToArray()))[^1].Result);
        var replay = turns[^1] with { Items = [turns[^1].Items.Single() with { StructuredPayloadJson = turns[^3].Items.Single().StructuredPayloadJson }] };
        var replayed = await Prompt(attachments, [.. turns[..^1], replay]);
        Assert.All(replayed, result => Assert.IsType<string>(result.Result));
        Assert.Contains("Image unavailable", Assert.IsType<string>(replayed[^1].Result));
        var marker = turns[^1].Items.Single().StructuredPayloadJson;
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.AdoptToolImageAsync(image with { StructuredPayloadJson = marker }, context, default, Browser));
        Assert.Contains("score 70.", Assert.IsType<string>((await Prompt(new AgentAttachmentService(scope.Context), turns))[^1].Result));
        attachments.DeleteSessionData(session);
        Assert.IsType<string>((await Prompt(attachments, turns))[^1].Result);
    }

    [Fact]
    public async Task OnlyAcceptedCapturesEvictFramesAcrossSessions()
    {
        using var scope = RegressionTestPackageScope.Create();
        var attachments = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        var image = Image() with { ToolId = "browser" };
        var run = Guid.NewGuid();
        var sessions = Enumerable.Range(0, 17).Select(_ => Guid.NewGuid()).ToArray();
        AgentToolExecutionContext Context(int i) => new(sessions[i], RunId: run, RunRevision: 1, ToolCallId: "capture");
        async Task<string> Capture(int i) =>
            (await tools.AdoptToolImageAsync(image, Context(i), default, Browser)).StructuredPayloadJson!;

        var first = await Capture(0);
        var second = await Capture(1);
        for (var i = 2; i < 16; i++) await Capture(i);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tools.AdoptToolImageAsync(image, Context(16), new CancellationToken(true), Browser));
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.AdoptToolImageAsync(
            Image(digest: new('0', 64)) with { ToolId = "browser" }, Context(16), default, Browser));
        Assert.Equal(Png, attachments.ReadBrowserFrame(new(run, sessions[0], 1), "capture", first));
        Assert.Null(attachments.ReadBrowserFrame(new(Guid.NewGuid(), sessions[0], 1), "capture", first));
        Assert.Null(attachments.ReadBrowserFrame(new(run, sessions[1], 1), "capture", first));
        var newest = await Capture(16);
        Assert.Null(attachments.ReadBrowserFrame(new(run, sessions[0], 1), "capture", first));
        Assert.Equal(Png, attachments.ReadBrowserFrame(new(run, sessions[1], 1), "capture", second));
        Assert.Equal(Png, attachments.ReadBrowserFrame(new(run, sessions[16], 1), "capture", newest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScreenshotQuotaDoesNotDeletePreviouslyStoredImages(bool byteQuota)
    {
        using var scope = RegressionTestPackageScope.Create();
        var attachments = new AgentAttachmentService(scope.Context);
        var session = Guid.NewGuid();
        AgentAttachmentMetadata? first = null;
        for (var index = 0; index < (byteQuota ? 1 : 64); index++)
        {
            var stored = await attachments.StoreToolImageAsync(session, Guid.NewGuid(), Png, default);
            first ??= stored.Metadata;
        }
        string? filledPath = null;
        if (byteQuota)
        {
            filledPath = attachments.GetAttachmentContentPath(first!);
            using var file = File.OpenWrite(filledPath);
            file.SetLength(32 * 1024 * 1024);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => attachments.StoreToolImageAsync(session, Guid.NewGuid(), Png, default));
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        var run = Guid.NewGuid();
        var frame = await tools.AdoptToolImageAsync(Image() with { ToolId = "browser" },
            new(session, RunId: run, RunRevision: 1, ToolCallId: "shot"), default, Browser);
        Assert.Equal(Png, attachments.ReadBrowserFrame(new(run, session, 1), "shot", frame.StructuredPayloadJson!));
        if (byteQuota) Assert.Equal(32 * 1024 * 1024, new FileInfo(filledPath!).Length);
        else Assert.Equal(Png, await attachments.ReadAttachmentBytesAsync(first!));
    }
}
