using System.Text;
using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Tests;
using Xunit;

namespace Sunder.Package.Agent.Execution.Local.Tests;

public sealed partial class FilesToolSourceRefactorTests
{
    [Theory]
    [InlineData("{\"path\":\"file.txt\",\"offset\":1,\"limit\":10}")]
    [InlineData("{\"path\":\"file.txt\",\"oldString\":\"same\",\"newString\":\"same\"}")]
    [InlineData("{\"path\":\"file.txt\",\"oldString\":\"old\",\"newString\":null}")]
    public async Task EditArgumentValidation_IsPureAndRejectsReadShapedOrUnchangedEdits(string json)
    {
        var target = new MemoryExecutionTarget(new Dictionary<string, string> { ["file.txt"] = "old" });
        var (source, _, _) = CreateSource(target);
        var result = await source.ValidateArgumentsAsync(new("edit", json));
        Assert.True(result?.IsError);
        Assert.Equal("files-arguments-invalid", result?.ErrorCode);
        Assert.Equal(0, target.MutationCallCount);
        Assert.Equal("old", target.Files["file.txt"]);
    }

    [Fact]
    public async Task EditArgumentValidation_AcceptsOptionalNullAndEditSummaryUsesChangedLines()
    {
        var target = new MemoryExecutionTarget(new Dictionary<string, string>
        { ["file.txt"] = new string('x', 16000) + "\nold\n" });
        var (source, _, context) = CreateSource(target);
        var request = new AgentToolRequest("edit", "{\"path\":\"file.txt\",\"oldString\":\"old\",\"newString\":\"new\",\"replaceAll\":null}");
        Assert.Null(await source.ValidateArgumentsAsync(request));
        var result = await source.ExecuteAsync(context, request);
        Assert.False(result.IsError, result.Content);
        Assert.Contains("1 replacement(s), +1/-1 lines", result.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("16000", result.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("image/png")]
    [InlineData("application/pdf")]
    public async Task LocalReadReturnsOriginalMediaAndNeverOffersItAsEditableText(string mediaType)
    {
        using var scope = RegressionTestPackageScope.Create();
        var root = Path.Combine(scope.RootPath, "workspace");
        var (source, context) = await CreateLocalSourceAsync(scope, root);
        var bytes = mediaType == "application/pdf" ? "%PDF-1.4\nbody\n%%EOF\n"u8.ToArray()
            : Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGO4I2fzHwAFRgI258Nk7wAAAABJRU5ErkJggg==");
        var path = Path.Combine(root, "sample.bin");
        await File.WriteAllBytesAsync(path, bytes);
        var read = await source.ExecuteAsync(context, new("read", """{"path":"sample.bin"}"""));
        Assert.False(read.IsError, read.Content);
        Assert.Contains(mediaType, read.Content);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), read.Content);
        using var payload = JsonDocument.Parse(read.StructuredPayloadJson!);
        Assert.Equal("sunder.tool-media.v1", payload.RootElement.GetProperty("type").GetString());
        Assert.Equal(bytes, payload.RootElement.GetProperty("bytes").GetBytesFromBase64());

        var range = await source.ExecuteAsync(context, new("read", """{"path":"sample.bin","offset":1,"limit":3}"""));
        Assert.Equal(AgentFileReadErrorCodes.BinaryFile, range.ErrorCode);
        var candidates = await source.ExecuteAsync(context, new("read", """{"path":"sample.bin","nearText":"body"}"""));
        Assert.Equal(AgentFileReadErrorCodes.BinaryFile, candidates.ErrorCode);
        Assert.Null(candidates.StructuredPayloadJson);
        var edit = await source.ExecuteAsync(context, new("edit", """{"path":"sample.bin","oldString":"body","newString":"modified"}"""));
        Assert.True(edit.IsError);
        Assert.Null(edit.StructuredPayloadJson);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task LocalReadRejectsOversizeMediaWithoutReturningPartialBytes()
    {
        using var scope = RegressionTestPackageScope.Create();
        var root = Path.Combine(scope.RootPath, "workspace");
        var (source, context) = await CreateLocalSourceAsync(scope, root);
        using (var file = File.Create(Path.Combine(root, "large.pdf")))
        {
            file.Write("%PDF-1.7\n"u8);
            file.SetLength(2 * 1024 * 1024 + 1);
        }
        var result = await source.ExecuteAsync(context, new("read", """{"path":"large.pdf"}"""));
        Assert.Equal(AgentFileReadErrorCodes.TooLarge, result.ErrorCode);
        Assert.Null(result.StructuredPayloadJson);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("\n", "1: ")]
    [InlineData("\n\n", "1: \n2: ")]
    [InlineData("text\n\n", "1: text\n2: ")]
    public async Task NativeRead_PreservesEmptySelectedLines(string content, string expected)
    {
        using var scope = RegressionTestPackageScope.Create();
        var root = Path.Combine(scope.RootPath, "workspace");
        var (source, context) = await CreateLocalSourceAsync(scope, root);
        await File.WriteAllTextAsync(Path.Combine(root, "file.txt"), content);

        var result = await source.ExecuteAsync(context, new("read", "{\"path\":\"file.txt\"}"));

        Assert.False(result.IsError, result.Content);
        Assert.False(result.WasTruncated);
        Assert.Equal(expected.Replace("\n", Environment.NewLine, StringComparison.Ordinal), result.Content);
    }

    [Theory]
    [InlineData("", 2)]
    [InlineData("one\n", 2)]
    [InlineData("one\ntwo", 3)]
    public async Task LegacyRead_OutOfRangeIsNotAnEmptySuccessfulRead(string content, int offset)
    {
        var target = new MemoryExecutionTarget(new Dictionary<string, string> { ["file.txt"] = content });
        var (source, _, context) = CreateSource(target);

        var result = await source.ExecuteAsync(context, new("read", JsonSerializer.Serialize(new { path = "file.txt", offset })));

        Assert.True(result.IsError);
        Assert.Equal(AgentFileReadErrorCodes.RangeOutsideFile, result.ErrorCode);
    }

    [Fact]
    public async Task LegacyRead_BoundsBytesAndLongLinesAndOffersAContinuation()
    {
        var target = new MemoryExecutionTarget(new Dictionary<string, string>
        { ["file.txt"] = string.Join('\n', Enumerable.Range(1, 100).Select(index => index + new string('界', 3000))) });
        var (source, _, context) = CreateSource(target);
        var result = await source.ExecuteAsync(context, new("read", "{\"path\":\"file.txt\"}"));
        Assert.False(result.IsError, result.Content);
        Assert.True(result.WasTruncated);
        Assert.True(Encoding.UTF8.GetByteCount(result.Content!) <= 50 * 1024);
        Assert.Contains("line shortened", result.Content, StringComparison.Ordinal);
        Assert.Contains("Continue with offset=", result.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuardedWriteAndEdit_RejectStaleContentWithoutBlindRetry(bool edit)
    {
        var target = new MemoryExecutionTarget(new Dictionary<string, string> { ["file.txt"] = "old" })
        { BeforeMutationCall = 1, BeforeMutation = current => current.Files["file.txt"] = "concurrent" };
        var (source, _, context) = CreateSource(target);
        var args = edit ? "{\"path\":\"file.txt\",\"oldString\":\"old\",\"newString\":\"new\"}"
            : "{\"path\":\"file.txt\",\"content\":\"new\"}";
        var result = await source.ExecuteAsync(context, new(edit ? "edit" : "write", args));
        Assert.True(result.IsError);
        Assert.Equal("file-content-changed", result.ErrorCode);
        Assert.Equal(1, target.MutationCallCount);
        Assert.Equal("concurrent", target.Files["file.txt"]);
    }

    [Fact]
    public async Task EditMissReturnsNoExcerptsAndFollowUpReadUsesItsOwnResourcePermission()
    {
        var target = new MemoryExecutionTarget(new Dictionary<string, string>
        {
            ["file.txt"] = "Outside this page: switch light on\nordinary line\nSwitch   LIGHT on  // room A\nSwitch light OFF\n",
        });
        var (source, _, context) = CreateSource(target);
        var edit = new AgentToolRequest("edit", """{"path":"file.txt","oldString":"switch light On","newString":"off"}""");
        var miss = await source.ExecuteAsync(context, edit);
        Assert.True(miss.IsError);
        Assert.Contains("nearText", miss.Content);
        Assert.DoesNotContain("room A", miss.Content);
        Assert.Equal(0, target.MutationCallCount);

        var read = new AgentToolRequest("read", """{"path":"file.txt","offset":2,"limit":3,"nearText":"switch light on"}""");
        Assert.Null(await source.ValidateArgumentsAsync(read));
        var permission = Assert.IsType<AgentPermissionRequest>(await source.BuildPermissionRequestAsync(context, read));
        Assert.Equal("files.read", permission.ActionId);
        Assert.Equal("file.txt", permission.Path);
        Assert.Null(await source.PreflightExecutionAsync(context, read));
        var result = await source.ExecuteAsync(context, read);
        Assert.False(result.IsError, result.Content);
        Assert.Contains("3: Switch   LIGHT on  // room A", result.Content);
        Assert.DoesNotContain("Outside this page", result.Content);
        Assert.DoesNotContain("ordinary line", result.Content);
        Assert.Equal(0, target.MutationCallCount);
    }

    [Fact]
    public async Task ReadCandidateValidationRejectsUnknownKeysAndMalformedFragmentsBeforeAccess()
    {
        var (source, target, context) = CreateSource(new MemoryExecutionTarget());
        foreach (var json in new[]
        {
            """{"path":"file.txt","near":"sample"}""",
            """{"path":"file.txt","nearText":42}""",
            """{"path":"file.txt","nearText":"  "}""",
            """{"path":"file.txt","nearText":"first\nsecond"}""",
            JsonSerializer.Serialize(new { path = "file.txt", nearText = new string('a', 161) }),
        })
        {
            var read = new AgentToolRequest("read", json);
            Assert.Equal("files-arguments-invalid", (await source.ValidateArgumentsAsync(read))?.ErrorCode);
            Assert.Equal("files-arguments-invalid", (await source.PreflightExecutionAsync(context, read))?.ErrorCode);
        }
        Assert.Null(target.LastReadRequest);
    }

    [Fact]
    public async Task AmbiguousEdit_PerformsNoMutations()
    {
        var target = new MemoryExecutionTarget(new Dictionary<string, string> { ["file.txt"] = "old\nold" });
        var (source, _, context) = CreateSource(target);
        var edit = await source.ExecuteAsync(context, new("edit", "{\"path\":\"file.txt\",\"oldString\":\"old\",\"newString\":\"new\"}"));
        Assert.True(edit.IsError);
        Assert.Contains("matches 2", edit.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("lines 1, 2", edit.Content);
        Assert.Equal(0, target.MutationCallCount);
        Assert.Equal("old\nold", target.Files["file.txt"]);
    }
}
