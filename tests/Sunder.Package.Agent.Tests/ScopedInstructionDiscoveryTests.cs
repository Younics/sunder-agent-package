extern alias LocalWorker;
extern alias DockerWorker;

using DockerWorker::Sunder.Package.Agent.Execution.Docker;
using LocalWorker::Sunder.Package.Agent.Execution.Local;
using AgentScopedInstructionDiscoveryRequest = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentScopedInstructionDiscoveryRequest;
using AgentScopedInstructionDiscoveryResult = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentScopedInstructionDiscoveryResult;
using AgentScopedInstructionProbe = LocalWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentScopedInstructionProbe;
using DockerModels = DockerWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Tests;
using Xunit;

namespace Sunder.Package.Agent.Execution.Local.Tests;

public sealed class ScopedInstructionDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        TemporaryDirectory.GetPhysicalTemporaryRoot(),
        "sunder-scoped-instruction-tests",
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("local")]
    [InlineData("docker")]
    public async Task Discovery_ReturnsOnlyExactRootToTargetAgentsFiles(string targetKind)
    {
        var workspace = Path.Combine(_root, "workspace");
        var target = Path.Combine(workspace, "src", "feature");
        var unrelated = Path.Combine(workspace, "other");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(unrelated);
        await File.WriteAllTextAsync(Path.Combine(workspace, "AGENTS.md"), "root instructions");
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "AGENTS.md"), "nested instructions");
        await File.WriteAllTextAsync(Path.Combine(unrelated, "AGENTS.md"), "unrelated instructions");
        await File.WriteAllTextAsync(Path.Combine(target, "agents.md"), "wrong case");

        var result = targetKind == "local"
            ? ToProjection(await DiscoverLocalAsync([workspace], target))
            : ToProjection(await DiscoverDockerAsync(workspace, target));

        var scope = Assert.Single(result.Scopes);
        Assert.Equal(targetKind == "local" ? Physical(target) : "/workspace/src/feature", scope.TargetDirectory);
        Assert.Equal(targetKind == "local" ? Physical(workspace) : "/workspace", scope.ScopeRoot);
        Assert.Equal(2, scope.Documents.Count);
        Assert.Contains(scope.Documents, document => document.Content == "root instructions");
        Assert.Contains(scope.Documents, document => document.Content == "nested instructions");
        Assert.All(scope.Documents, document => Assert.False(document.WasTruncated));
        Assert.DoesNotContain(scope.Documents, document => document.Content.Contains("unrelated", StringComparison.Ordinal));
        Assert.False(result.WasTruncated);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("docker")]
    public async Task Discovery_RejectsOversizedInstructionFiles(string targetKind)
    {
        var workspace = Path.Combine(_root, "oversized", targetKind);
        Directory.CreateDirectory(workspace);
        var file = Path.Combine(workspace, "AGENTS.md");
        var complete = new string('x', 32_000);
        await File.WriteAllTextAsync(file, complete);
        var accepted = await Discover();
        Assert.False(accepted.WasTruncated);
        Assert.Equal(complete, Assert.Single(Assert.Single(accepted.Scopes).Documents).Content);

        await File.AppendAllTextAsync(file, "x");
        var rejected = await Discover();
        Assert.True(rejected.WasTruncated);
        Assert.Empty(Assert.Single(rejected.Scopes).Documents);

        // A chain of individually valid files must also fit, including headings.
        await File.WriteAllTextAsync(file, complete);
        var nested = Directory.CreateDirectory(Path.Combine(workspace, "nested")).FullName;
        await File.WriteAllTextAsync(Path.Combine(nested, "AGENTS.md"), new string('中', 16_000));
        var chain = targetKind == "local"
            ? ToProjection(await DiscoverLocalAsync([workspace], nested))
            : ToProjection(await DiscoverDockerAsync(workspace, nested));
        Assert.True(chain.WasTruncated);
        Assert.Empty(Assert.Single(chain.Scopes).Documents);

        async Task<DiscoveryProjection> Discover() => targetKind == "local"
            ? ToProjection(await DiscoverLocalAsync([workspace], workspace))
            : ToProjection(await DiscoverDockerAsync(workspace, workspace));
    }

    [FileSystemFact(
        TestFileSystemCapability.DirectorySymbolicLinks,
        "Local scoped-instruction escape checks require directory symbolic links.")]
    public async Task LocalDiscovery_UsesMostSpecificContainingRootAndRejectsOutsideAndSymlinkEscapes()
    {
        var outer = Path.Combine(_root, "outer");
        var inner = Path.Combine(outer, "inner");
        var target = Path.Combine(inner, "src");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outer, "AGENTS.md"), "outer");
        await File.WriteAllTextAsync(Path.Combine(inner, "AGENTS.md"), "inner");
        await File.WriteAllTextAsync(Path.Combine(outside, "AGENTS.md"), "outside");

        var result = await DiscoverLocalAsync([outer, inner], target, outside);

        var contained = Assert.Single(result.Scopes);
        Assert.Equal(Physical(inner), contained.ScopeRoot);
        Assert.DoesNotContain(contained.Documents, document => document.Content == "outer");
        Assert.Contains(contained.Documents, document => document.Content == "inner");

        var escape = Path.Combine(inner, "escape");
        Directory.CreateSymbolicLink(escape, outside);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DiscoverLocalAsync([outer, inner], Path.Combine(escape, "file.txt")));
    }

    [Fact]
    public async Task LocalDiscovery_RejectsAncestorChainsBeyondSixtyFour()
    {
        var workspace = Path.Combine(_root, "deep");
        Directory.CreateDirectory(workspace);
        await File.WriteAllTextAsync(Path.Combine(workspace, "AGENTS.md"), "root");
        var target = workspace;
        for (var index = 0; index < 70; index++)
        {
            target = Path.Combine(target, $"d{index}");
            Directory.CreateDirectory(target);
        }
        await File.WriteAllTextAsync(Path.Combine(target, "AGENTS.md"), "deepest");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DiscoverLocalAsync([workspace], target));

        Assert.Contains("64-directory limit", exception.Message, StringComparison.Ordinal);
    }

    [FileSystemTheory(
        TestFileSystemCapability.FileSymbolicLinks,
        "Instruction-file escape checks require file symbolic links.")]
    [InlineData("local")]
    [InlineData("docker")]
    public async Task Discovery_RejectsInstructionFileSymlinkEscapes(string targetKind)
    {
        var workspace = Path.Combine(_root, "symlink-workspace");
        var outside = Path.Combine(_root, "outside-policy.md");
        Directory.CreateDirectory(workspace);
        await File.WriteAllTextAsync(outside, "outside policy");
        File.CreateSymbolicLink(Path.Combine(workspace, "AGENTS.md"), outside);

        if (targetKind == "local")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await DiscoverLocalAsync([workspace], workspace));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await DiscoverDockerAsync(workspace, workspace));
        }
    }

    [Fact]
    public async Task DockerDiscovery_FingerprintChangesWithContainerIdentity()
    {
        var workspace = Path.Combine(_root, "identity-workspace");
        Directory.CreateDirectory(workspace);
        var first = await DiscoverDockerAsync(
            workspace,
            workspace,
            "container-one image signature");
        var second = await DiscoverDockerAsync(
            workspace,
            workspace,
            "container-two image signature");

        Assert.NotEqual(first.TargetFingerprint, second.TargetFingerprint);
    }

    [FileSystemTheory(
        TestFileSystemCapability.FileSymbolicLinks,
        "File-target parent resolution requires file symbolic links.")]
    [InlineData("local")]
    [InlineData("docker")]
    public async Task FileTargetSymlink_UsesFollowedParentWhileDeleteUsesLinkParent(string targetKind)
    {
        var workspace = Path.Combine(_root, "target-link", targetKind, "workspace");
        var outside = Path.Combine(_root, "target-link", targetKind, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(workspace, "AGENTS.md"), "workspace policy");
        var target = Path.Combine(outside, "target.txt");
        await File.WriteAllTextAsync(target, "target");
        var link = Path.Combine(workspace, "link.txt");
        File.CreateSymbolicLink(link, target);

        var followedProbe = new AgentScopedInstructionProbe { Path = link, IsDirectory = false, FollowFinalSymbolicLink = true };
        var deleteProbe = new AgentScopedInstructionProbe { Path = link, IsDirectory = false, FollowFinalSymbolicLink = false };
        if (targetKind == "local")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await DiscoverLocalProbesAsync([workspace], [followedProbe]));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await DiscoverLocalProbesAsync([workspace], [deleteProbe]));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await DiscoverDockerProbesAsync(workspace, [followedProbe]));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await DiscoverDockerProbesAsync(workspace, [deleteProbe]));
        }
    }

    [PlatformFact(TestPlatform.Unix, "Newlines are not valid Windows path components.")]
    public async Task DockerDiscovery_PreservesNewlinePathsWithoutProtocolEncoding()
    {
        var workspace = Path.Combine(_root, "newline-workspace");
        var target = Path.Combine(workspace, "line\nbreak");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(workspace, "AGENTS.md"), "newline policy");

        var result = await DiscoverDockerAsync(workspace, target);

        Assert.Equal("/workspace/line\nbreak", Assert.Single(result.Scopes).TargetDirectory);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("docker")]
    public async Task Discovery_RejectsMoreThanSixtyFourProbes(string targetKind)
    {
        var workspace = Path.Combine(_root, "probe-limit", targetKind);
        Directory.CreateDirectory(workspace);
        var probes = Enumerable.Range(0, 65)
            .Select(index => new AgentScopedInstructionProbe { Path = Path.Combine(workspace, index.ToString()), IsDirectory = true, FollowFinalSymbolicLink = true })
            .ToArray();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (targetKind == "local")
            {
                await DiscoverLocalProbesAsync([workspace], probes);
            }
            else
            {
                await DiscoverDockerProbesAsync(workspace, probes);
            }
        });
    }

    [Fact]
    public async Task DockerDiscovery_RejectsProbeOutsideConfiguredBind()
    {
        var workspace = Path.Combine(_root, "outside-bind");
        Directory.CreateDirectory(workspace);
        var outside = Path.Combine(_root, "not-mounted");
        Directory.CreateDirectory(outside);

        var exception = await Assert.ThrowsAsync<DockerStructuredBindRequiredException>(async () =>
            await DiscoverDockerProbesAsync(
                workspace,
                [new AgentScopedInstructionProbe { Path = outside, IsDirectory = true, FollowFinalSymbolicLink = true }]));

        Assert.Equal(DockerPathResolver.StructuredBindRequiredErrorCode, exception.ErrorCode);
    }

    [Fact]
    public async Task DockerDiscovery_KeepsProbeBoundToSelectedContainerMountWhenHostRootsAreNested()
    {
        var outer = Path.Combine(_root, "nested-mounts", "outer");
        var inner = Path.Combine(outer, "inner");
        var target = Path.Combine(inner, "target");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(outer, "AGENTS.md"), "outer policy");
        await File.WriteAllTextAsync(Path.Combine(inner, "AGENTS.md"), "inner policy");
        var config = new DockerExecutionRuntimeConfig(
            "test-image",
            "test-container",
            "/bin/sh",
            [],
            [
                new DockerExecutionMount(outer, "/workspace/outer"),
                new DockerExecutionMount(inner, "/workspace/inner"),
            ],
            "/workspace/outer");

        var result = await new DockerFileSystemExecutor().DiscoverScopedInstructionsAsync(
            config,
            new DockerModels.AgentScopedInstructionDiscoveryRequest
            {
                Probes = [new DockerModels.AgentScopedInstructionProbe { Path = "/workspace/outer/inner/target", IsDirectory = true, FollowFinalSymbolicLink = true }],
            },
            "namespace",
            CancellationToken.None);

        var discoveredScope = Assert.Single(result.Scopes);
        Assert.Equal("/workspace/outer", discoveredScope.ScopeRoot);
        Assert.Equal("/workspace/outer/inner/target", discoveredScope.TargetDirectory);
        Assert.Equal(
            ["/workspace/outer/AGENTS.md", "/workspace/outer/inner/AGENTS.md"],
            discoveredScope.Documents.Select(document => document.Path));
    }

    private static async Task<AgentScopedInstructionDiscoveryResult> DiscoverLocalAsync(
        IReadOnlyList<string> roots,
        params string[] directories)
        => await DiscoverLocalProbesAsync(
            roots,
            directories.Select(path => new AgentScopedInstructionProbe { Path = path, IsDirectory = true, FollowFinalSymbolicLink = true }).ToArray());

    private static async Task<AgentScopedInstructionDiscoveryResult> DiscoverLocalProbesAsync(
        IReadOnlyList<string> roots,
        IReadOnlyList<AgentScopedInstructionProbe> probes)
        => await LocalScopedInstructionDiscovery.DiscoverAsync(
            new LocalExecutionRuntimeConfig(
                roots.Select(Path.GetFullPath).ToArray(),
                Path.GetFullPath(roots[0])),
            new AgentScopedInstructionDiscoveryRequest { Probes = probes },
            CancellationToken.None);

    private static async Task<DockerModels.AgentScopedInstructionDiscoveryResult> DiscoverDockerAsync(
        string workspace,
        string target,
        string namespaceFingerprint = "test-container")
    {
        return await DiscoverDockerProbesAsync(
            workspace,
            [new AgentScopedInstructionProbe { Path = target, IsDirectory = true, FollowFinalSymbolicLink = true }],
            namespaceFingerprint);
    }

    private static async Task<DockerModels.AgentScopedInstructionDiscoveryResult> DiscoverDockerProbesAsync(
        string workspace,
        IReadOnlyList<AgentScopedInstructionProbe> probes,
        string namespaceFingerprint = "test-container")
    {
        var config = new DockerExecutionRuntimeConfig(
            "test-image",
            "test-container",
            "/bin/sh",
            [],
            [new DockerExecutionMount(workspace, "/workspace")],
            "/workspace");
        return await new DockerFileSystemExecutor().DiscoverScopedInstructionsAsync(
            config,
            new DockerModels.AgentScopedInstructionDiscoveryRequest
            {
                Probes = probes.Select(probe => new DockerModels.AgentScopedInstructionProbe
                {
                    Path = "/workspace/" + Path.GetRelativePath(workspace, probe.Path).Replace(Path.DirectorySeparatorChar, '/'),
                    IsDirectory = probe.IsDirectory,
                    FollowFinalSymbolicLink = probe.FollowFinalSymbolicLink,
                }).ToArray(),
            },
            namespaceFingerprint,
            CancellationToken.None);
    }

    private static DiscoveryProjection ToProjection(AgentScopedInstructionDiscoveryResult result)
        => new(
            result.Scopes.Select(scope => new DiscoveryScope(
                scope.TargetDirectory,
                scope.ScopeRoot,
                scope.Documents.Select(document => new DiscoveryDocument(document.Content, document.WasTruncated)).ToArray())).ToArray(),
            result.WasTruncated);

    private static DiscoveryProjection ToProjection(DockerModels.AgentScopedInstructionDiscoveryResult result)
        => new(
            result.Scopes.Select(scope => new DiscoveryScope(
                scope.TargetDirectory,
                scope.ScopeRoot,
                scope.Documents.Select(document => new DiscoveryDocument(document.Content, document.WasTruncated)).ToArray())).ToArray(),
            result.WasTruncated);

    private sealed record DiscoveryProjection(IReadOnlyList<DiscoveryScope> Scopes, bool WasTruncated);

    private sealed record DiscoveryScope(string TargetDirectory, string ScopeRoot, IReadOnlyList<DiscoveryDocument> Documents);

    private sealed record DiscoveryDocument(string Content, bool WasTruncated);

    private static string Physical(string path)
        => LocalPathResolver.ResolvePhysicalPath(path);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }
}
