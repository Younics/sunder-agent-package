using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Services.BehaviorLoops;
using Sunder.Package.Agent.Storage;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentToolImageTests
{
    private const string Browser = "younics.ai.agent.tools.browser";
    private const string Files = "younics.ai.agent.tools.files";
    private static byte[] Png => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGO4I2fzHwAFRgI258Nk7wAAAABJRU5ErkJggg==");
    private static AgentToolResult Image(byte[]? bytes = null, string? digest = null)
    {
        bytes ??= Png;
        return new("maker_screenshot", "Package screenshot", "Image", StructuredPayloadJson: JsonSerializer.Serialize(new
        { type = "sunder.tool-image.v1", mediaType = "image/png", sha256 = digest ?? Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes }));
    }

    private static AgentToolResult Read(byte[] bytes) => new("read", "Read sample.bin", "Read media from sample.bin.",
        AgentToolMedia.Encode(AgentToolMedia.DetectType(bytes)!, bytes));

    [Fact]
    public async Task RepeatedReadsShareVerifiedBytesAcrossRunsButKeepCallOwnershipAndEarlierVersions()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var sessions = new AgentSessionService(store);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Images");
        var session = sessions.CreateSession("Review", workspaceId: workspace.WorkspaceId).SessionId;
        var files = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, files);
        var context = new AgentToolExecutionContext(session, RunId: Guid.NewGuid(), RunRevision: 1);
        var results = new List<AgentAttachmentMetadata>();
        for (var i = 0; i < 70; i++)
        {
            if (i == 64)
            {
                files = new AgentAttachmentService(scope.Context);
                tools = new AgentToolService(null!, null!, null!, null!, null!, files);
                context = context with { RunId = Guid.NewGuid() };
            }
            var call = $"read-{i}";
            var result = await tools.AdoptToolImageAsync(Read(Png), context with { ToolCallId = call }, default, Files);
            Assert.DoesNotContain(Convert.ToBase64String(Png), result.StructuredPayloadJson);
            results.Add(AgentToolService.ReadStoredToolImage(result.StructuredPayloadJson)!);
            if (i == 69)
                sessions.AppendToolResultTurn(session, call, "read", "{}", result.Content, result.Summary,
                    result.StructuredPayloadJson, null, false, false, null, null);
        }
        Assert.Equal(70, results.Select(r => r.AttachmentId).Distinct().Count());
        var original = Assert.Single(results.Select(r => r.StorageRelativePath).Distinct());
        Assert.Equal(original, Assert.Single(store.ListReferencedAttachmentPaths()));
        Assert.Single(Directory.EnumerateFiles(scope.RootPath, "*-tool-output.*", SearchOption.AllDirectories));
        var changed = new byte[] { 0xff, 0xd8, 0xff, 0x11, 0xff, 0xd9 };
        var updated = await tools.AdoptToolImageAsync(Read(changed), context with { ToolCallId = "changed" }, default, Files);
        var current = AgentToolService.ReadStoredToolImage(updated.StructuredPayloadJson)!;
        Assert.NotEqual(original, current.StorageRelativePath);
        Assert.Equal(changed, await files.ReadAttachmentBytesAsync(current));
        Assert.Equal(1, files.CleanupOrphans(store.ListReferencedAttachmentPaths(), DateTimeOffset.MaxValue));
        Assert.Equal(Png, await files.ReadAttachmentBytesAsync(results[0]));
        var damaged = Png;
        damaged[48] ^= 1;
        var path = files.GetAttachmentContentPath(results[0]);
        await File.WriteAllBytesAsync(path, damaged);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            tools.AdoptToolImageAsync(Read(Png), context with { ToolCallId = "damaged" }, default, Files));
        Assert.Equal(damaged, await File.ReadAllBytesAsync(path));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.AdoptToolImageAsync(
            Read(changed), context with { ToolCallId = "canceled" }, new CancellationToken(true), Files));
        Assert.Single(Directory.EnumerateFiles(scope.RootPath, "*-tool-output.*", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        files.DeleteSessionData(session);
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.ReadAttachmentBytesAsync(results[^1]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParallelReadsChargeOneRemainingSlotOnceAndNeverShareBudgetsAcrossSessions(bool bytes)
    {
        using var scope = RegressionTestPackageScope.Create();
        var files = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, files);
        var context = new AgentToolExecutionContext(Guid.NewGuid(), RunId: Guid.NewGuid(), RunRevision: 1);
        var session = context.SessionId!.Value;
        var original = await files.StoreToolImageAsync(session, Guid.NewGuid(), Png, default);
        if (bytes)
        {
            using var filler = File.OpenWrite(files.GetAttachmentContentPath(original.Metadata));
            filler.SetLength(32 * 1024 * 1024 - Png.Length);
        }
        else
            for (var i = 1; i < 63; i++) await files.StoreToolImageAsync(session, Guid.NewGuid(), Png, default);
        var other = new byte[Png.Length];
        "GIF89a"u8.CopyTo(other);
        async Task<AgentAttachmentMetadata?> TryRead(int i)
        {
            try
            {
                var result = await tools.AdoptToolImageAsync(Read(i % 2 == 0 ? Png : other),
                    context with { ToolCallId = $"race-{i}" }, default, Files);
                return AgentToolService.ReadStoredToolImage(result.StructuredPayloadJson);
            }
            catch (ToolMediaQuotaException error)
            {
                Assert.Contains(bytes ? "32 MiB" : "64", error.Message);
                return null;
            }
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(TryRead));
        var accepted = results.OfType<AgentAttachmentMetadata>().ToArray();
        Assert.Equal(4, accepted.Length);
        Assert.Single(accepted.Select(r => r.StorageRelativePath).Distinct());
        Assert.Equal(4, accepted.Select(r => r.AttachmentId).Distinct().Count());
        var child = await tools.AdoptToolImageAsync(Read(Png), context with
            { SessionId = Guid.NewGuid(), RunId = Guid.NewGuid(), ToolCallId = "child" }, default, Files);
        files.DeleteSessionData(session);
        Assert.Equal(Png, await files.ReadAttachmentBytesAsync(AgentToolService.ReadStoredToolImage(child.StructuredPayloadJson)!));
    }

    [Fact]
    public async Task FullLegacySessionCanReuseAValidatedOriginalWithoutReassigningTheOldCall()
    {
        using var scope = RegressionTestPackageScope.Create();
        var files = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, files);
        var session = Guid.NewGuid();
        var run = Guid.NewGuid();
        var owner = AgentToolService.ToolImageOwner(run, "legacy");
        var legacy = await files.StoreAttachmentAsync(session, owner, new("tool-output.png", "image/png", Png));
        for (var i = 1; i < 64; i++) await files.StoreToolImageAsync(session, Guid.NewGuid(), Png, default);
        var adopted = await tools.AdoptToolImageAsync(Read(Png), new(session, RunId: run, RunRevision: 1, ToolCallId: "again"), default, Files);
        var shared = AgentToolService.ReadStoredToolImage(adopted.StructuredPayloadJson)!;
        var next = AgentToolService.ToolImageOwner(run, "again");
        Assert.Equal(legacy.Metadata.StorageRelativePath, shared.StorageRelativePath);
        Assert.True(AgentAttachmentService.OwnsToolImage(session, owner, 1, legacy.Metadata));
        Assert.False(AgentAttachmentService.OwnsToolImage(session, next, 1, legacy.Metadata));
        Assert.True(AgentAttachmentService.OwnsToolImage(session, next, 1, shared));
        Assert.False(AgentAttachmentService.OwnsToolImage(session, next, 2, shared));
        Assert.False(AgentAttachmentService.OwnsToolImage(Guid.NewGuid(), next, 1, shared));
        Assert.Equal(Png, await files.ReadAttachmentBytesAsync(legacy.Metadata));
    }

    [Fact]
    public async Task PromptKeepsDistinctFileImagesFromTheLatestBatchThroughCompaction()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var store = new AgentLocalStore(scope.Context);
        var files = new AgentAttachmentService(scope.Context);
        var tools = new AgentToolService(null!, null!, null!, null!, null!, files);
        var sessions = new AgentSessionService(store);
        var workspace = new AgentWorkspaceService(store).CreateWorkspace("Inspection");
        var session = sessions.CreateSession("Review", workspaceId: workspace.WorkspaceId).SessionId;
        var admission = store.AdmitUserTurn(new(Guid.NewGuid(), session, "profile", workspace.WorkspaceId, "Compare images",
            AgentRunAdmissionKind.Normal, null, new string('a', 64), []));
        var lease = new AgentDurableRunLease(admission.Run);
        Assert.NotNull(sessions.TryBeginAdmittedRunExecution(lease, "Running"));
        var run = lease.Key.RunId;
        var revision = lease.Key.RunRevision;
        var user = admission.UserTurn!;
        var caps = new AgentProviderRunCapabilities(true, true, true, "fixture", SupportsImageInput: true);
        async Task Batch(params (string Call, byte[]? Bytes)[] reads)
        {
            var requests = reads.Select(read =>
            {
                var tool = read.Bytes is null ? "browser" : "read";
                var args = read.Bytes is null ? """{"action":"screenshot"}""" : JsonSerializer.Serialize(new { path = read.Call + ".bin" });
                return new AgentToolExecutionPreparation(new(read.Call, tool, args), true,
                    AgentToolInvocationFingerprint.Create(tool, args), read.Bytes is null ? Browser : Files);
            }).ToArray();
            var prepared = sessions.PrepareToolExecutions(lease, requests);
            foreach (var (read, entry) in reads.Zip(prepared))
            {
                var execution = entry.Execution;
                sessions.StartToolExecution(lease, execution.ExecutionId, execution.InvocationFingerprint);
                var adopted = await tools.AdoptToolImageAsync(read.Bytes is null ? Image() with { ToolId = "browser" } : Read(read.Bytes),
                    new(session, RunId: run, RunRevision: revision, ToolCallId: read.Call), default, read.Bytes is null ? Browser : Files);
                sessions.CompleteToolExecution(lease, execution.ExecutionId, AgentToolExecutionStatus.Completed, adopted, "completed");
            }
        }
        var pipeline = new AgentPromptPreparationPipeline(new AgentSystemPromptComposer(null!), files);
        async Task<Dictionary<string, object?>> Prompt(bool roundTrip = false)
        {
            var projection = new AgentSessionContextProjectionService(sessions).BuildProjection(
                session, store.ListTurns(session), user.TurnId, caps, promptOverheadTokens: int.MaxValue);
            var messages = await pipeline.BuildPromptMessagesAsync(projection.PromptTurns, user.TurnId, false, false, caps, default, run, revision);
            if (roundTrip)
            {
                var wire = await AgentChatMapper.FromChatMessagesAsync(messages, default);
                Assert.Equal(8, wire.SelectMany(m => m.Contents).Count(c => c.Content is not null));
                messages = await AgentChatMapper.ToChatMessagesAsync(wire, default);
            }
            return messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToDictionary(r => r.CallId, r => r.Result);
        }
        static byte[] Media(object? part) =>
            Assert.Single(Assert.IsAssignableFrom<IEnumerable<AIContent>>(part).OfType<DataContent>()).Data.ToArray();

        await Batch(("prior", "GIF89a old"u8.ToArray()));
        var images = Enumerable.Range(0, 8).Select(i => (Call: $"image-{i}", Bytes: System.Text.Encoding.ASCII.GetBytes($"GIF89a {i}"))).ToArray();
        await Batch([("over-limit", "GIF89a earlier"u8.ToArray()), ("duplicate", images[1].Bytes), .. images]);
        var prompt = await Prompt();
        Assert.Contains("newest", Assert.IsType<string>(prompt["prior"]));
        Assert.Contains("same", Assert.IsType<string>(prompt["duplicate"]), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("limit", Assert.IsType<string>(prompt["over-limit"]));
        prompt = await Prompt(roundTrip: true);
        foreach (var image in images) Assert.Equal(image.Bytes, Media(prompt[image.Call]));

        await Batch(("other", images[0].Bytes), ("capture", null));
        prompt = await Prompt();
        Assert.Single(prompt.Values.OfType<IEnumerable<AIContent>>());
        Assert.Equal(Png, Media(prompt["capture"]));

        await Batch(("older-capture", null), ("fresh", images[0].Bytes));
        prompt = await Prompt();
        Assert.Single(prompt.Values.OfType<IEnumerable<AIContent>>());
        Assert.Equal(images[0].Bytes, Media(prompt["fresh"]));

        var large = Enumerable.Range(0, 4).Select(i =>
        {
            var bytes = new byte[AgentToolMedia.MaximumBytes];
            "GIF89a"u8.CopyTo(bytes);
            bytes[^1] = (byte)i;
            return (Call: $"large-{i}", Bytes: bytes);
        }).ToArray();
        await Batch([("over-bytes", Png), .. large, ("unsupported", "%PDF-1.7"u8.ToArray())]);
        prompt = await Prompt();
        Assert.Contains("8 MiB", Assert.IsType<string>(prompt["over-bytes"]));
        Assert.Contains("does not support", Assert.IsType<string>(prompt["unsupported"]));
        Assert.Equal(4, prompt.Values.OfType<IEnumerable<AIContent>>().Count());
        foreach (var image in large) Assert.True(Media(prompt[image.Call]).AsSpan().SequenceEqual(image.Bytes));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptIncludesOnlyNewestCurrentRunImageAndKeepsBytesInTypedContent(bool fileRead)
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
            var result = await tools.AdoptToolImageAsync(fileRead ? Read(Png) : Image(),
                new(session.SessionId, RunId: runId, RunRevision: 1, ToolCallId: call), default, fileRead ? Files : null);
            turns.Add(sessions.AppendToolCallTurn(session.SessionId, AgentMessageRole.Assistant, call, result.ToolId, "{}") with { RunId = runId, RunRevision = 1 });
            turns.Add(sessions.AppendToolResultTurn(session.SessionId, call, result.ToolId, "{}", result.Content, result.Summary,
                result.StructuredPayloadJson, null, false, false, null, null) with { RunId = runId, RunRevision = 1 });
        }
        var pipeline = new AgentPromptPreparationPipeline(new AgentSystemPromptComposer(null!), attachments);
        var capabilities = new AgentProviderRunCapabilities(true, true, true, "fixture", SupportsImageInput: true);
        var messages = await pipeline.BuildPromptMessagesAsync(turns, user.TurnId, false, false, capabilities, default, runId, 1);
        var imageResult = Assert.Single(messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>(), result => result.Result is IEnumerable<AIContent>);
        Assert.Equal("capture-1", imageResult.CallId);
        var earlier = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().First();
        Assert.Contains("newest", Assert.IsType<string>(earlier.Result));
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
        Assert.Null(AgentToolService.GetStructuredResultText(imageItem.StructuredPayloadJson, null));
        var missingCaption = imageItem with
        {
            TextContent = null, ResultSummary = null,
            StructuredPayloadJson = JsonSerializer.Serialize(new
            {
                attachment = metadata, type = fileRead ? "sunder.stored-tool-media.v1" : AgentToolService.StoredToolImageType,
                structuredContent = new string('x', 4096),
            }),
        };
        Assert.Null(AgentToolService.GetStructuredResultText(missingCaption.StructuredPayloadJson, null));
        Assert.Equal("Tool result: recorded", AgentSessionContinuitySummaryBuilder.RenderTurnData(
            imageTurn with { Items = [missingCaption] }));
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.AdoptToolImageAsync(
            Image() with { StructuredPayloadJson = imageItem.StructuredPayloadJson },
            new(session.SessionId, RunId: runId, RunRevision: 1, ToolCallId: "forged"), default));
        var foreignItem = imageItem with { StructuredPayloadJson = JsonSerializer.Serialize(new { type = AgentToolService.StoredToolImageType,
            attachment = metadata with { StorageRelativePath = Guid.NewGuid().ToString("N") + "/foreign/image.png" } }) };
        var foreignTurns = turns.Select(turn => turn.TurnId == imageTurn.TurnId ? turn with { Items = [foreignItem] } : turn).ToArray();
        var foreignMessages = await pipeline.BuildPromptMessagesAsync(foreignTurns, user.TurnId, false, false, capabilities, default, runId, 1);
        Assert.DoesNotContain(foreignMessages.SelectMany(message => message.Contents).OfType<FunctionResultContent>(), result => result.Result is IEnumerable<AIContent>);
        var borrowed = imageItem with { StructuredPayloadJson = turns[2].Items.Single().StructuredPayloadJson };
        var replay = await pipeline.BuildPromptMessagesAsync([.. turns[..^1], imageTurn with { Items = [borrowed] }],
            user.TurnId, false, false, capabilities, default, runId, 1);
        Assert.Contains("unavailable", Assert.IsType<string>(replay.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result));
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
        Assert.Contains("does not support", Assert.IsType<string>(unsupported.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result));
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
        await Assert.ThrowsAsync<ToolMediaQuotaException>(() => attachments.StoreToolImageAsync(session, Guid.NewGuid(), Png, default));
        var tools = new AgentToolService(null!, null!, null!, null!, null!, attachments);
        var run = Guid.NewGuid();
        var frame = await tools.AdoptToolImageAsync(Image() with { ToolId = "browser" },
            new(session, RunId: run, RunRevision: 1, ToolCallId: "shot"), default, Browser);
        Assert.Equal(Png, attachments.ReadBrowserFrame(new(run, session, 1), "shot", frame.StructuredPayloadJson!));
        if (byteQuota) Assert.Equal(32 * 1024 * 1024, new FileInfo(filledPath!).Length);
        else Assert.Equal(Png, await attachments.ReadAttachmentBytesAsync(first!));
    }
}
