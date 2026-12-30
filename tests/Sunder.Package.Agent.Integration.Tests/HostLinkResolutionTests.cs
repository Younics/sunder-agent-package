extern alias BuilderApp;
extern alias LocalWorker;

using BuilderApp::Sunder.Package.Agent.Builder;
using LocalWorker::Sunder.Agent.Execution.Common;
using Sunder.Package.Agent.TestSupport;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class HostLinkResolutionTests
{
    [FileSystemFact(TestFileSystemCapability.DirectorySymbolicLinks, "Path resolution requires directory links.")]
    public void MakerAndLocalResolveRelativeLinksBeforeAppendingMissingSegments()
    {
        using var temporary = TemporaryDirectory.Create("host-links");
        var parent = Directory.CreateDirectory(temporary.GetPath("parent")).FullName;
        var sibling = Directory.CreateDirectory(temporary.GetPath("sibling")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(parent, "first"), "second");
        Directory.CreateSymbolicLink(Path.Combine(parent, "second"), Path.Combine("..", "sibling", "missing"));
        var candidate = Path.Combine(parent, "first", "nested", "project");
        var expected = Path.Combine(sibling, "missing", "nested", "project");
        var maker = new BuilderPathService();
        Assert.Equal(Path.Combine(HostPath.ResolvePhysical(sibling), "missing", "nested", "project"),
            HostPath.ResolvePhysical(candidate));
        Assert.Equal(maker.CanonicalEntryPoint(expected), maker.CanonicalEntryPoint(candidate));
        Assert.Throws<InvalidOperationException>(() => maker.ResolveContainedHostPath(candidate, parent));
        Assert.False(Directory.Exists(Path.Combine(sibling, "missing")));

        var cycle = Path.Combine(parent, "cycle");
        Directory.CreateSymbolicLink(cycle, "cycle");
        Assert.ThrowsAny<IOException>(() => HostPath.ResolvePhysical(cycle));
        Assert.ThrowsAny<IOException>(() => maker.CanonicalEntryPoint(cycle));
    }
}
