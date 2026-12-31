extern alias BuilderApp;

using System.IO.Compression;
using BuilderApp::Sunder.Package.Agent.Builder;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class BuilderPackageOperationsTests
{
    [Fact]
    public async Task RetiredSourceObservationIsRetryableAndDoesNotBecomeAnActivationCleanupFailure()
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("observation-recovery");
        await fixture.Model.LoadSelectedProjectAsync();
        var attempts = 0;
        fixture.Backend.Inspection = (_, _) => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<BuilderProjectInspection>(new Sunder.Sdk.Rpc.SunderRpcException(new(Sunder.Sdk.Rpc.SunderRpcErrorKind.Unavailable,
                "rpc.binding.retired", "The selected service lifetime ended.")))
            : Task.FromResult(row.Inspection!);
        await BuilderUiFixture.WaitAsync(() => row.ErrorMessage.Contains("Source observation unavailable", StringComparison.Ordinal));
        await BuilderUiFixture.WaitAsync(() => attempts >= 2 && !row.HasError);
        Assert.True(row.HasSession);
        Assert.False(Assert.Single(fixture.Development.Sessions).Disposed);
    }

    [Theory]
    [InlineData(BuilderProjectKind.Dotnet, "net10.0", "net11.0", "runtime", "net11.0")]
    [InlineData(BuilderProjectKind.Dotnet, "net11.0", "net10.0", "app", "net11.0")]
    [InlineData(BuilderProjectKind.Node, "net10.0", null, "runtime", "node24")]
    public async Task ApplyRejectsOldTargetsWithoutEvaluatingTheProject(
        BuilderProjectKind kind, string worker, string? app, string role, string expected)
    {
        await using var fixture = new BuilderUiFixture();
        using var package = RegressionTestPackageScope.Create();
        var root = new BuilderPathService().ResolveContainedHostPath(package.RootPath, Path.GetTempPath());
        var project = BuilderUiFixture.Project("old-output", kind);
        project = project with { ProjectFolder = root, EntryPoint = Path.Combine(root, Path.GetFileName(project.EntryPoint)) };
        var folder = Path.Combine(root, "sunder-dev");
        await BuilderTestDevelopmentOutput.WriteFilesAsync(project, folder, worker, app);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.PackageOperations.SelectApplyAsync(project, folder, default));
        Assert.Contains($"{role} target", error.Message);
        Assert.Contains(expected, error.Message);
        Assert.Empty(fixture.Development.Loads);
        Assert.Empty(fixture.Backend.Starts);
    }

    [Theory]
    [InlineData(1, true, false, null, false, true)]
    [InlineData(2, true, true, "browser", false, true)]
    [InlineData(2, true, true, "browser", true, true)]
    [InlineData(2, true, true, null, true, false)]
    [InlineData(2, true, true, "", true, false)]
    [InlineData(2, false, true, "browser", false, false)]
    [InlineData(2, true, false, null, false, false)]
    [InlineData(1, true, true, "browser", false, false)]
    [InlineData(1, true, false, "orphan", false, false)]
    public Task BrowserOutputRequiresItsOwnEntryPointAndANativeApp(
        int version, bool nativeApp, bool browser, string? html, bool shared, bool valid)
        => CheckOutputAsync(version, nativeApp, browser, html, shared, valid);

    [Theory]
    [InlineData("role")]
    [InlineData("kind")]
    [InlineData("entryPoint")]
    [InlineData("sdkVersion")]
    [InlineData("views")]
    [InlineData("requiredHostCapabilities")]
    [InlineData("targetFramework")]
    [InlineData("avaloniaVersion")]
    [InlineData("executionRuntime")]
    public Task BrowserOutputRejectsInvalidTargetDeclarations(string field)
        => CheckOutputAsync(2, true, true, "browser", false, false, invalidBrowserField: field);

    [Theory]
    [InlineData("browser-wasm/index.html")]
    [InlineData("browser-wasm/app.js")]
    [InlineData("native/App.dll")]
    public Task BrowserOutputRejectsMissingIndexedPayload(string path)
        => CheckOutputAsync(2, true, true, "browser", true, false, missingFile: path);

    private static async Task CheckOutputAsync(int version, bool nativeApp, bool browser, string? html,
        bool shared, bool valid, string? invalidBrowserField = null, string? missingFile = null)
    {
        using var package = RegressionTestPackageScope.Create();
        var root = new BuilderPathService().ResolveContainedHostPath(package.RootPath, Path.GetTempPath());
        var project = BuilderUiFixture.Project("browser-output") with { ProjectFolder = root, EntryPoint = Path.Combine(root, "Package.csproj") };
        var folder = Path.Combine(root, "sunder-dev");
        var archivePath = Path.Combine(root, "test.sunderpkg");
        await BuilderTestDevelopmentOutput.WriteFilesAsync(project, folder, "net11.0", nativeApp ? "net11.0" : null,
            version, browser, html, shared, invalidBrowserField);
        var rid = BuilderToolchainPlatform.Current.DotnetRid;
        if (missingFile is not null)
            File.Delete(Path.Combine(folder, "payload", "app", missingFile.Replace("native/", rid + "/")));
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                archive.CreateEntryFromFile(file, Path.GetRelativePath(folder, file).Replace('\\', '/'));
        Task<string> Development() => BuilderProjectDriverOutputs.ValidateDevelopmentAsync(folder, project, rid, false, default);
        Task Archive() => BuilderProjectDriverOutputs.ValidateArchiveAsync(archivePath, project, rid, default);
        if (valid)
        {
            Assert.Equal(64, (await Development()).Length);
            await Archive();
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(Development);
            await Assert.ThrowsAsync<InvalidDataException>(Archive);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdenticalOutputIsUnchangedOnlyWhileItsAppliedOwnerIsHealthy(bool faulted)
    {
        await using var fixture = new BuilderUiFixture();
        using var package = RegressionTestPackageScope.Create();
        var root = new BuilderPathService().ResolveContainedHostPath(package.RootPath, Path.GetTempPath());
        var project = BuilderUiFixture.Project("apply-health") with { ProjectFolder = root, EntryPoint = Path.Combine(root, "Package.csproj") };
        var folder = Path.Combine(root, "sunder-dev");
        var identity = await BuilderTestDevelopmentOutput.WriteAsync(project, folder);
        fixture.Development.PackageIdResolver = _ => project.PackageId;
        var owner = await fixture.PackageOperations.LoadAsync(project, folder, default);
        var handle = Assert.Single(fixture.Development.Sessions);
        handle.Status = handle.Status with { AppliedRevision = new(Guid.NewGuid(), 1, identity), AppReadiness = faulted ? PackageDevelopmentAppReadiness.Quarantined : PackageDevelopmentAppReadiness.Activated };
        handle.OnReload = (_, _, _) =>
        {
            var revision = new PackageDevelopmentRevision(Guid.NewGuid(), 5, identity);
            handle.Status = handle.Status with { AppliedRevision = revision, RuntimeRevision = revision, AppReadiness = PackageDevelopmentAppReadiness.Activated };
            return Task.FromResult(revision);
        };
        var selection = await fixture.PackageOperations.SelectApplyAsync(project, null, default);
        var result = await fixture.PackageOperations.ApplyBuiltAsync(selection, Guid.NewGuid().ToString("N"), default);
        Assert.Equal(faulted ? "reloaded" : "unchanged", result.Effect);
        Assert.Equal(faulted ? 1 : 0, handle.Reloads.Count);
        Assert.Same(owner, fixture.PackageOperations.GetSession(project.EntryPoint));
        Assert.Single(fixture.Development.Loads);
        Assert.Empty(fixture.Backend.Starts);
    }

    [Fact]
    public async Task SharedOperationsWorkWithoutOpeningMakerAndUiBorrowsTheSameOwner()
    {
        await using var fixture = new BuilderUiFixture();
        var project = BuilderUiFixture.Project("headless-maker");
        fixture.Backend.Projects[project.EntryPoint] = project;
        var result = await fixture.PackageOperations.RunJobAsync(new() { Operation = "build", Kind = project.Kind,
            EntryPoint = project.EntryPoint, ProjectFolder = project.ProjectFolder });
        Assert.Empty(fixture.Development.Loads);
        var owner = await fixture.PackageOperations.LoadAsync(project, result.DevelopmentFolder!, default);
        Assert.True(owner.HasHandle);
        Assert.Empty(fixture.Model.Projects);
        var row = await fixture.OpenAsync("headless-maker");
        await fixture.Model.LoadSelectedProjectAsync();
        Assert.Single(fixture.Development.Loads);
        Assert.Single(fixture.Backend.Starts);
        await fixture.Model.UnloadSelectedProjectAsync();
        Assert.True(Assert.Single(fixture.Development.Sessions).Disposed);
        Assert.False(row.HasSession);
    }

    [Fact]
    public async Task ShellOutputReloadRejectsCorruptOutputWithoutBuildingOrRetiringTheExistingOwner()
    {
        await using var fixture = new BuilderUiFixture();
        using var package = RegressionTestPackageScope.Create();
        var folderRoot = new BuilderPathService().ResolveContainedHostPath(package.RootPath, Path.GetTempPath());
        var project = BuilderUiFixture.Project("shell-output-reload") with { ProjectFolder = folderRoot, EntryPoint = Path.Combine(folderRoot, "Package.csproj") };
        var folder = Path.Combine(project.ProjectFolder, "sunder-dev");
        await BuilderTestDevelopmentOutput.WriteAsync(project, folder);
        fixture.Development.PackageIdResolver = _ => project.PackageId;
        var owner = await fixture.PackageOperations.LoadAsync(project, folder, default);
        var handle = Assert.Single(fixture.Development.Sessions);
        await File.AppendAllTextAsync(Path.Combine(folder, "payload", "runtime", BuilderToolchainPlatform.Current.DotnetRid, "Worker.dll"), "corrupt");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.PackageOperations.ReloadBuiltOutputAsync(project, Guid.NewGuid().ToString("N")));
        Assert.Empty(handle.Reloads);
        Assert.Null(owner.PendingHotreload);
        Assert.False(handle.Disposed);
        var identity = await BuilderTestDevelopmentOutput.WriteAsync(project, folder);
        var id = Guid.NewGuid().ToString("N");
        Assert.Equal(identity, (await fixture.PackageOperations.ReloadBuiltOutputAsync(project, id)).SourceContentIdentity);
        Assert.Equal((id, identity), Assert.Single(handle.Reloads));
        Assert.Single(fixture.Development.Loads);
        Assert.Empty(fixture.Backend.Starts);
    }

    [Fact]
    public async Task HotreloadBuildsOnceAppliesTheExactOutputAndRetainsTheSameDevelopmentOwner()
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("explicit-hotreload");
        await fixture.Model.LoadSelectedProjectAsync();
        var handle = Assert.Single(fixture.Development.Sessions);
        await fixture.Model.HotreloadSelectedProjectAsync();
        var build = Assert.Single(fixture.Backend.Starts, request => request.Operation == "build");
        var reload = Assert.Single(handle.Reloads);
        Assert.Equal(build.Id, reload.OperationId);
        Assert.Equal(fixture.Backend.Jobs[build.Id!].DevelopmentContentIdentity, reload.Identity);
        Assert.Single(fixture.Development.Loads);
        Assert.False(handle.Disposed);
        Assert.False(row.HotreloadPending);
        Assert.Contains("Hotreload applied revision", row.StatusText);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task UnsuccessfulBuildCannotStartReloadOrRetireTheLastGoodOwner(string state)
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("failed-hotreload");
        await fixture.Model.LoadSelectedProjectAsync();
        var handle = Assert.Single(fixture.Development.Sessions);
        fixture.Backend.Result = request => fixture.Backend.DefaultResult(request) with { State = state, DevelopmentContentIdentity = null };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.PackageOperations.HotreloadAsync(row.Inspection!));
        Assert.Empty(handle.Reloads);
        Assert.False(handle.Disposed);
        Assert.Null(fixture.PackageOperations.GetSession(row.EntryPoint)!.PendingHotreload);
    }

    [Fact]
    public async Task LostReloadAcknowledgementBlocksOtherMutationsAndExplicitResolutionNeverRebuilds()
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("lost-hotreload");
        await fixture.Model.LoadSelectedProjectAsync();
        var handle = Assert.Single(fixture.Development.Sessions);
        var revision = new PackageDevelopmentRevision(Guid.NewGuid(), 7, new('c', 64));
        handle.OnReload = (_, _, _) => throw new IOException("Commit response lost.");
        await Assert.ThrowsAsync<IOException>(() => fixture.PackageOperations.HotreloadAsync(row.Inspection!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.PackageOperations.RunJobAsync(new()
        { Operation = "build", Kind = row.Kind!.Value, EntryPoint = row.EntryPoint, ProjectFolder = row.ProjectFolder }));
        handle.OnReload = (_, _, _) => { handle.Status = handle.Status with { RuntimeRevision = revision, AppliedRevision = revision }; return Task.FromResult(revision); };
        Assert.Equal(revision, await fixture.PackageOperations.HotreloadAsync(row.Inspection!));
        Assert.Single(fixture.Backend.Starts, request => request.Operation == "build");
        Assert.Equal(2, handle.Reloads.Count);
        Assert.Single(handle.Reloads.Distinct());
    }

    [Fact]
    public async Task CancelledAppliedObservationResumesOnlyTheRecordedOutcomeAndRejectsAnUnrelatedRevision()
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("observe-hotreload");
        await fixture.Model.LoadSelectedProjectAsync();
        var handle = Assert.Single(fixture.Development.Sessions);
        var committed = new PackageDevelopmentRevision(Guid.NewGuid(), 7, new('c', 64));
        var entered = BuilderUiFixture.Signal();
        handle.OnReload = (_, _, _) =>
        {
            handle.Status = handle.Status with { AppliedRevision = new(committed.RuntimeInstanceId, committed.SessionGeneration, new('d', 64)) };
            entered.TrySetResult(); return Task.FromResult(committed);
        };
        using var cancel = new CancellationTokenSource();
        var operation = fixture.PackageOperations.HotreloadAsync(row.Inspection!, cancellationToken: cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(operation.IsCompleted);
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(cancel.Token, error.CancellationToken);
        handle.Status = handle.Status with { AppliedRevision = committed };
        Assert.Equal(committed, await fixture.PackageOperations.HotreloadAsync(row.Inspection!));
        Assert.Single(handle.Reloads);
        Assert.Single(fixture.Backend.Starts, request => request.Operation == "build");
    }
}
