extern alias LocalWorker;

using LocalWorker::Sunder.Package.Agent.Execution.Local;
using Xunit;
using AgentFileReadRequest = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentFileReadRequest;
using AgentFileSearchKind = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentFileSearchKind;
using AgentFileSearchRequest = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentFileSearchRequest;
using AgentFileWriteRequest = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentFileWriteRequest;
using AgentFileReadErrorCodes = Sunder.Package.Agent.Contracts.Models.AgentFileReadErrorCodes;

namespace Sunder.Package.Agent.Execution.Local.Tests;

public sealed partial class LocalFileRangeReadTests : IDisposable
{
    private readonly string _root = Path.Combine(
        TemporaryDirectory.GetPhysicalTemporaryRoot(),
        "sunder-local-range-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ReadFileAsync_WithRange_ReturnsOnlyRequestedLines()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "large.txt");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 5000).Select(index => $"line-{index}"));
        var config = new LocalExecutionRuntimeConfig([_root], _root);

        var result = await LocalFileSystemExecutor.ReadFileAsync(
            config,
            new AgentFileReadRequest { Path = "large.txt", Offset = 2500, Limit = 2 },
            allowOutsideConfiguredScope: false,
            CancellationToken.None);

        Assert.Equal("line-2500\nline-2501", result.Content);
        Assert.True(result.WasTruncated);
    }

    [Fact]
    public async Task ReadFileAsync_FullReadAndDirectoryListing_AreBounded()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(
            Path.Combine(_root, "oversized.txt"),
            Enumerable.Repeat((byte)'x', HostFileSystemLimits.MaxFullFileReadBytes + 1).ToArray());
        var directory = Path.Combine(_root, "many");
        Directory.CreateDirectory(directory);
        for (var index = 0; index <= HostFileSystemLimits.MaxDirectoryEntries; index++)
        {
            File.Create(Path.Combine(directory, $"{index:D5}.txt")).Dispose();
        }

        var config = new LocalExecutionRuntimeConfig([_root], _root);
        var file = await LocalFileSystemExecutor.ReadFileAsync(config, new AgentFileReadRequest { Path = "oversized.txt" }, false, CancellationToken.None);
        var listing = await LocalFileSystemExecutor.ReadFileAsync(config, new AgentFileReadRequest { Path = "many" }, false, CancellationToken.None);

        Assert.True(file.IsError);
        Assert.Equal(AgentFileReadErrorCodes.TooLarge, file.ErrorCode);
        Assert.True(listing.IsError);
        Assert.Equal(AgentFileReadErrorCodes.TooLarge, listing.ErrorCode);
        Assert.Empty(listing.Content);
        Assert.Null(listing.TotalLines);
        Assert.Contains("narrower directory", listing.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MutationGates_AreEvictedAfterUse()
    {
        Directory.CreateDirectory(_root);
        var config = new LocalExecutionRuntimeConfig([_root], _root);
        using var root = HostSecurePathEngine.OpenRoot(_root);

        for (var index = 0; index < 100; index++)
        {
            var result = await LocalFileSystemExecutor.WriteFileAsync(
                config,
                new AgentFileWriteRequest { Path = $"file-{index}.txt", Content = "content", Overwrite = false },
                false,
                CancellationToken.None);
            Assert.False(result.IsError, result.Summary);
            Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(_root, $"file-{index}.txt")));
            Assert.False(HostMutationCoordinator.IsEntered(root.Handle.Identity));
        }
    }

    [Fact]
    public async Task RangedReadAndSearch_EnforceByteAndLineBudgets()
    {
        Directory.CreateDirectory(_root);
        var config = new LocalExecutionRuntimeConfig([_root], _root);
        await File.WriteAllTextAsync(
            Path.Combine(_root, "long-line.txt"),
            "needle" + new string('x', HostFileSystemLimits.MaxLineCharacters));
        await using (var oversized = new FileStream(
                         Path.Combine(_root, "oversized-range.txt"),
                         FileMode.CreateNew,
                         FileAccess.Write,
                         FileShare.None))
        {
            oversized.SetLength(HostFileSystemLimits.MaxRangedReadBytes + 1);
        }

        var longLine = await LocalFileSystemExecutor.ReadFileAsync(
            config,
            new AgentFileReadRequest { Path = "long-line.txt", Offset = 1, Limit = 1 },
            false,
            CancellationToken.None);
        var oversizedRange = await LocalFileSystemExecutor.ReadFileAsync(
            config,
            new AgentFileReadRequest { Path = "oversized-range.txt", Offset = 1, Limit = 1 },
            false,
            CancellationToken.None);
        var search = await LocalSecureFileSearch.ExecuteAsync(
            config,
            new AgentFileSearchRequest { Path = "long-line.txt", Kind = AgentFileSearchKind.Grep, Pattern = "needle", Literal = false, Hidden = false },
            false,
            approvedResourceReferences: null,
            CancellationToken.None);

        Assert.Equal(AgentFileReadErrorCodes.TooLarge, longLine.ErrorCode);
        Assert.Equal(AgentFileReadErrorCodes.TooLarge, oversizedRange.ErrorCode);
        Assert.Empty(search.Matches);
        Assert.True(search.WasTruncated);
    }

    [Fact]
    public async Task GrepKeepsTheMatchWhenALineExceedsTheEntireOutputBudget()
    {
        Directory.CreateDirectory(_root);
        var line = new string('x', 75_000) + " found-42 " + new string('y', 500);
        await File.WriteAllLinesAsync(Path.Combine(_root, "long.txt"), [line, "found-9"]);
        var search = await LocalSecureFileSearch.ExecuteAsync(
            new LocalExecutionRuntimeConfig([_root], _root),
            new AgentFileSearchRequest { Path = "long.txt", Kind = AgentFileSearchKind.Grep, Pattern = @"found-\d+", Literal = false, Hidden = false },
            false, approvedResourceReferences: null, CancellationToken.None);

        Assert.False(search.WasTruncated);
        Assert.Collection(search.Matches, first =>
        {
            Assert.Equal(1, first.LineNumber);
            Assert.InRange(first.Text!.Length, 1, 240);
            Assert.StartsWith("…", first.Text);
            Assert.Contains("x found-42 y", first.Text);
            Assert.EndsWith("…", first.Text);
        }, second => Assert.Equal("found-9", second.Text));
    }

    [Fact]
    public void TraversalBudget_EnforcesDepthEntryNameAndCancellationBounds()
    {
        Assert.Throws<LocalSecurePathException>(() =>
            new HostTraversalBudget(CancellationToken.None)
                .Visit(HostFileSystemLimits.MaxTraversalDepth + 1, "entry"));

        var entries = new HostTraversalBudget(CancellationToken.None);
        for (var index = 0; index < HostFileSystemLimits.MaxTraversalEntries; index++)
        {
            entries.Visit(0, string.Empty);
        }
        Assert.Throws<LocalSecurePathException>(() => entries.Visit(0, string.Empty));

        var names = new HostTraversalBudget(CancellationToken.None);
        var largeName = new string('x', 1024 * 1024);
        for (var index = 0; index < 16; index++)
        {
            names.Visit(0, largeName);
        }
        Assert.Throws<LocalSecurePathException>(() => names.Visit(0, "x"));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            new HostTraversalBudget(cancellation.Token).Visit(0, "entry"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
