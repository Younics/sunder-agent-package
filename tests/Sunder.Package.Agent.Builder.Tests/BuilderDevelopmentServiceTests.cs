extern alias BuilderApp;

using System.Text.Json;
using BuilderApp::Sunder.Package.Agent.Builder;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class BuilderDevelopmentServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maker-admission-tests-").FullName;

    [Fact]
    public async Task ContentReadPreservesTheCallersTokenWithoutRelabelingAnUnrelatedRpcCancellation()
    {
        using var caller = new CancellationTokenSource();
        using var transport = new CancellationTokenSource();
        var content = BuilderContent.Create(new { value = 1 });
        caller.Cancel();
        var read = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BuilderContent.ReadAsync<JsonDocument>(ValueTask.FromResult(content), caller.Token).AsTask());
        Assert.Equal(caller.Token, read.CancellationToken);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => content.OpenReadAsync().AsTask());

        transport.Cancel();
        var rpc = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BuilderContent.ReadAsync<JsonDocument>(ValueTask.FromCanceled<SunderContent>(transport.Token), caller.Token).AsTask());
        Assert.Equal(transport.Token, rpc.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringTheReadDoesNotHideStreamCleanupFailure(bool failRelease)
    {
        using var caller = new CancellationTokenSource();
        var failure = failRelease ? new IOException("Unable to release stream.") : null;
        var source = new CancelDuringRead(caller, failure);
        await using var content = SunderContent.FromStream(source, length: 1);
        var read = BuilderContent.ReadVerifiedBytesAsync(content, 1, "Invalid content.", caller.Token).AsTask();
        if (failure is null)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        else Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => read));
        Assert.Equal(1, source.Releases);
    }

    private sealed class CancelDuringRead(CancellationTokenSource caller, IOException? failure) : MemoryStream
    {
        internal int Releases;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            caller.Cancel();
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        public override ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Releases);
            Dispose();
            return failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);
        }
    }

    [Fact]
    public async Task AcceptedApplyHasActivationOwnershipNotRpcContextAndDuplicateAdmissionOnlyObserves()
    {
        await using var fixture = new BuilderUiFixture();
        var project = Project(fixture, "owned-admission");
        await PrepareBuiltOutputAsync(fixture, project);
        await using var service = new BuilderDevelopmentService(fixture.PackageOperations, fixture.Application, null!);
        var entered = BuilderUiFixture.Signal();
        var resume = BuilderUiFixture.Signal();
        var ambient = new AsyncLocal<string?> { Value = "incoming-rpc-lineage" };
        string? observedAmbient = "not-started";
        fixture.Development.BeforeLoad = async (_, _, token) =>
        {
            observedAmbient = ambient.Value;
            entered.TrySetResult();
            await resume.Task.WaitAsync(token);
        };
        using var caller = new CancellationTokenSource();
        var operation = Guid.NewGuid().ToString("N");
        var request = Request(project);
        using var accepted = await BuilderContent.ReadAsync<JsonDocument>(service.StartToolsetOperationAsync(operation, "apply", request, caller.Token), default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            caller.Cancel();
            Assert.Null(observedAmbient);
            Assert.Equal("incoming-rpc-lineage", ambient.Value);
            Assert.Equal("running", accepted.RootElement.GetProperty("state").GetString());
            resume.TrySetResult();
            await WaitForOperationAsync(service, operation, request, "succeeded");
            fixture.Backend.Projects[project.EntryPoint] = project with { SourceRevision = "later-source" };
            var repeated = Enumerable.Range(0, 8).Select(async _ =>
            {
                using var observed = await BuilderContent.ReadAsync<JsonDocument>(service.StartToolsetOperationAsync(operation, "apply", request), default);
                Assert.Equal("succeeded", observed.RootElement.GetProperty("state").GetString());
            });
            await Task.WhenAll(repeated);
            Assert.Empty(fixture.Backend.Starts);
            Assert.Single(fixture.Development.Loads);
            Assert.Empty(fixture.Model.Projects);
        }
        finally { resume.TrySetResult(); }
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("missing-preflight")]
    [InlineData("scope")]
    public async Task AdmissionRejectsChangedOrUnreviewedSourceBeforeAnyStart(string boundary)
    {
        await using var fixture = new BuilderUiFixture();
        var project = Project(fixture, "source-fence");
        await using var service = new BuilderDevelopmentService(fixture.PackageOperations, fixture.Application, null!);
        var json = boundary switch
        {
            "revision" => Request(project with { SourceRevision = "stale" }),
            "missing-preflight" => JsonSerializer.Serialize(new { project = new { project.EntryPoint, roots = new[] { project.ProjectFolder } } }),
            _ => JsonSerializer.Serialize(new { project = new { project.EntryPoint, roots = new[] { Path.Combine(project.ProjectFolder, "unrelated") }, expectedSourceRevision = project.SourceRevision } }),
        };
        await Assert.ThrowsAsync<SunderRpcException>(async () =>
        {
            using var response = await BuilderContent.ReadAsync<JsonDocument>(service.StartToolsetOperationAsync(Guid.NewGuid().ToString("N"), "apply", json), default);
        });
        Assert.Empty(fixture.Backend.Starts);
        Assert.Empty(fixture.Development.Loads);
    }

    [Fact]
    public async Task BoundedAdmissionNeverEvictsAMutationReceiptAndCannotReplayAnOldId()
    {
        await using var fixture = new BuilderUiFixture();
        var project = Project(fixture, "receipt-capacity");
        await PrepareBuiltOutputAsync(fixture, project);
        await using var service = new BuilderDevelopmentService(fixture.PackageOperations, fixture.Application, null!);
        var request = Request(project);
        var first = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 64; i++)
        {
            var id = i == 0 ? first : Guid.NewGuid().ToString("N");
            using var accepted = await BuilderContent.ReadAsync<JsonDocument>(service.StartToolsetOperationAsync(id, "apply", request), default);
            await WaitForOperationAsync(service, id, request, "succeeded");
        }
        await Assert.ThrowsAsync<SunderRpcException>(async () =>
        {
            using var overflow = await BuilderContent.ReadAsync<JsonDocument>(service.StartToolsetOperationAsync(Guid.NewGuid().ToString("N"), "apply", request), default);
        });
        using var original = await BuilderContent.ReadAsync<JsonDocument>(service.StartToolsetOperationAsync(first, "apply", request), default);
        Assert.Equal("succeeded", original.RootElement.GetProperty("state").GetString());
        Assert.Empty(fixture.Backend.Starts);
        Assert.Single(fixture.Development.Loads);
        Assert.Empty(Assert.Single(fixture.Development.Sessions).Reloads);
    }

    private BuilderProjectInspection Project(BuilderUiFixture fixture, string name)
    {
        var source = BuilderUiFixture.Project(name);
        var paths = new BuilderPathService();
        var folder = paths.ResolveContainedHostPath(Path.Combine(_root, name), Path.GetTempPath());
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Package.csproj"), "<Project><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        var project = source with { ProjectFolder = folder, EntryPoint = Path.Combine(folder, "Package.csproj") };
        fixture.Backend.Projects[project.EntryPoint] = project;
        return project;
    }
    private static string Request(BuilderProjectInspection project) => JsonSerializer.Serialize(new
    { project = new { entryPoint = project.EntryPoint, roots = new[] { project.ProjectFolder }, expectedSourceRevision = project.SourceRevision } });
    private static async Task PrepareBuiltOutputAsync(BuilderUiFixture fixture, BuilderProjectInspection project)
    {
        var identity = await BuilderTestDevelopmentOutput.WriteAsync(project, BuilderProjectDriverOutputs.DevelopmentFolder(project, "Debug"));
        fixture.Development.PackageIdResolver = _ => project.PackageId;
        fixture.Development.AfterLoad = session => session.Status = session.Status with { AppliedRevision = new(Guid.NewGuid(), 1, identity) };
    }
    private static async Task WaitForOperationAsync(BuilderDevelopmentService service, string id, string request, string state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var observed = await BuilderContent.ReadAsync<JsonDocument>(service.GetOperationAsync(id, request, timeout.Token), timeout.Token);
            if (observed.RootElement.GetProperty("state").GetString() == state) return;
            await Task.Delay(10, timeout.Token);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
