extern alias DockerWorker;

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using DockerWorker::Sunder.Package.Agent.Execution.Docker;
using Sunder.Package.Agent.Tests;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using Xunit;
using InMemoryPackageSecrets = Sunder.Package.Agent.Tests.InMemoryPackageSecrets;
using TestPackageRoleLocalWorkspace = Sunder.Package.Agent.Tests.TestPackageRoleLocalWorkspace;

namespace Sunder.Package.Agent.Execution.Local.Tests;

public sealed class DockerCatalogConsistencyTests : IDisposable
{
    private static readonly JsonSerializerOptions CatalogJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions PresentationJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "sunder-docker-catalog-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ListImagesAsync_IsPureAndPerformsNoWrites()
    {
        var context = new CountingPackageContext(_root);
        var catalog = new DockerImageCatalogService(context);

        Assert.Empty(await catalog.ListImagesAsync());
        Assert.Empty(await catalog.ListImagesAsync());

        Assert.Equal(0, context.State.WriteCount);
        Assert.Empty(await context.State.ListKeysAsync());
    }

    [Fact]
    public async Task AddAndDelete_EachCommitExactlyOnceAndReturnComputedSnapshot()
    {
        var context = new CountingPackageContext(_root);
        var catalog = new DockerImageCatalogService(context);

        var added = await catalog.AddImageAndListAsync("example/image:1.2.3");

        Assert.Equal(1, context.State.WriteCount);
        Assert.Equal(1, added.Snapshot.Revision);
        Assert.Equal("example/image:1.2.3", Assert.Single(added.Snapshot.Images).ImageReference);

        var deleted = await catalog.DeleteImageAndListAsync("example/image:1.2.3");

        Assert.Equal(2, context.State.WriteCount);
        Assert.Equal(2, deleted.Revision);
        Assert.Empty(deleted.Images);
    }

    [Fact]
    public async Task ConcurrentCatalogInstances_SerializeMutationsWithoutLostUpdate()
    {
        var context = new CountingPackageContext(_root);
        var first = new DockerImageCatalogService(context);
        var second = new DockerImageCatalogService(context);

        await Task.WhenAll(
            first.AddImageAsync("first/image:1.0"),
            second.AddImageAsync("second/image:2.0"));

        var snapshot = await first.GetSnapshotAsync();
        Assert.Equal(2, snapshot.Revision);
        Assert.Equal(
            ["first/image:1.0", "second/image:2.0"],
            snapshot.Images.Select(image => image.ImageReference).ToArray());
        Assert.Equal(2, context.State.WriteCount);
    }

    [Fact]
    public async Task ConcurrentCurrentSchemaValidationAndCatalogMutation_DoNotLoseImage()
    {
        var context = new CountingPackageContext(_root);
        await context.State.SetValueAsync(
            DockerImageCatalogService.ImagesKey,
            "{\"schemaVersion\":3,\"revision\":4,\"images\":[{\"imageReference\":\"existing/image:latest\",\"status\":0,\"lastPulledAtUtc\":null,\"lastMessage\":null}]}");
        context.State.BlockNextGet(DockerImageCatalogService.ImagesKey);
        var validation = new DockerPackageStorageValidation(context);

        var validationTask = validation.EnsureAsync();
        await context.State.BlockedGetEntered.WaitAsync(TimeSpan.FromSeconds(10));
        var addTask = new DockerImageCatalogService(context).AddImageAsync("added/image:1.0");
        context.State.ReleaseBlockedGet();
        await Task.WhenAll(validationTask, addTask);

        Assert.Equal(
            ["added/image:1.0", "existing/image:latest"],
            (await new DockerImageCatalogService(context).ListImagesAsync())
                .Select(image => image.ImageReference)
                .ToArray());
    }

    [Fact]
    public async Task StateInitialization_ActivationCancellationStopsUnderlyingValidationAndCanRetry()
    {
        var context = new CountingPackageContext(_root);
        await context.State.SetValueAsync(
            DockerImageCatalogService.ImagesKey,
            "{\"schemaVersion\":3,\"revision\":1,\"images\":[]}");
        context.State.BlockNextGet(DockerImageCatalogService.ImagesKey);
        var validation = new DockerPackageStorageValidation(context);
        using var cancellation = new CancellationTokenSource();

        var activation = validation.StartAsync(cancellation.Token);
        await context.State.BlockedGetEntered.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activation);
        context.State.ReleaseBlockedGet();
        await validation.StartAsync(CancellationToken.None);

        var validated = JsonSerializer.Deserialize<DockerImageCatalogState>(
            (await context.State.GetValueAsync(DockerImageCatalogService.ImagesKey))!,
            CatalogJsonOptions)!;
        Assert.Equal(DockerImageCatalogService.CurrentSchemaVersion, validated.SchemaVersion);
    }

    [Fact]
    public async Task DeleteDuringRefresh_DoesNotResurrectImageFromStaleCompletion()
    {
        var context = new CountingPackageContext(_root);
        var runner = new BlockingDockerCliRunner(context);
        var first = new DockerImageCatalogService(context, runner);
        var second = new DockerImageCatalogService(context, runner);
        await first.AddImageAsync("example/image:1.2.3");

        var refresh = first.RefreshImageAsync("example/image:1.2.3");
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await second.DeleteImageAsync("example/image:1.2.3");
        runner.Release.TrySetResult();
        await refresh;

        var snapshot = await first.GetSnapshotAsync();
        Assert.Equal(2, snapshot.Revision);
        Assert.Empty(snapshot.Images);
        Assert.Equal(2, context.State.WriteCount);
    }

    [Fact]
    public async Task NewerSameImageRefresh_PreventsOlderCompletionFromOverwritingStatus()
    {
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 2);
        var first = new DockerImageCatalogService(context, runner);
        var second = new DockerImageCatalogService(context, runner);
        await first.AddImageAsync("example/image:1.2.3");

        var older = first.RefreshImageAsync("example/image:1.2.3");
        await runner.Calls[0].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var newer = second.RefreshImageAsync("example/image:1.2.3");
        await runner.Calls[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runner.Calls[1].Response.TrySetResult(new DockerCliRunResult(
            0,
            string.Empty,
            TimedOut: false,
            WasTruncated: false));
        await newer;
        runner.Calls[0].Response.TrySetResult(new DockerCliRunResult(
            1,
            "older failure",
            TimedOut: false,
            WasTruncated: false));
        await older;

        var snapshot = await first.GetSnapshotAsync();
        var image = Assert.Single(snapshot.Images);
        Assert.Equal(DockerImageStatus.Ready, image.Status);
        Assert.Equal("Image is ready.", image.LastMessage);
        Assert.Equal(2, snapshot.Revision);
        Assert.Equal(2, context.State.WriteCount);
    }

    [Fact]
    public async Task FailedReadinessReservation_DoesNotSupersedeBlockedSuccessfulPull()
    {
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 3);
        var first = new DockerImageCatalogService(context, runner);
        var second = new DockerImageCatalogService(context, runner);
        await first.AddImageAsync("example/image:1.2.3");

        var pull = first.PullImageAsync("example/image:1.2.3");
        await runner.Calls[0].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var readiness = second.GetReadinessAsync("example/image:1.2.3");
        await runner.Calls[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runner.Calls[1].Response.TrySetResult(new DockerCliRunResult(
            1,
            "readiness unavailable",
            TimedOut: false,
            WasTruncated: false));
        Assert.False((await readiness).IsReady);

        runner.Calls[0].Response.TrySetResult(new DockerCliRunResult(
            0,
            string.Empty,
            TimedOut: false,
            WasTruncated: false));
        await runner.Calls[2].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runner.Calls[2].Response.TrySetResult(new DockerCliRunResult(
            0,
            string.Empty,
            TimedOut: false,
            WasTruncated: false));
        var pullResult = await pull;

        Assert.True(pullResult.Success);
        var image = Assert.Single(await first.ListImagesAsync());
        Assert.Equal(DockerImageStatus.Ready, image.Status);
        Assert.NotNull(image.LastPulledAtUtc);
        Assert.Equal("Image is ready.", image.LastMessage);
    }

    [Fact]
    public async Task OlderBlockedReadiness_CannotOverwriteNewerSuccessfulPull()
    {
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 3);
        var first = new DockerImageCatalogService(context, runner);
        var second = new DockerImageCatalogService(context, runner);
        await first.AddImageAsync("example/image:1.2.3");

        var readiness = first.GetReadinessAsync("example/image:1.2.3");
        await runner.Calls[0].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var pull = second.PullImageAsync("example/image:1.2.3");
        await runner.Calls[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runner.Calls[1].Response.TrySetResult(new DockerCliRunResult(
            0,
            string.Empty,
            TimedOut: false,
            WasTruncated: false));
        await runner.Calls[2].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runner.Calls[2].Response.TrySetResult(new DockerCliRunResult(
            0,
            string.Empty,
            TimedOut: false,
            WasTruncated: false));
        var pullResult = await pull;
        Assert.True(pullResult.Success);

        runner.Calls[0].Response.TrySetResult(new DockerCliRunResult(
            0,
            string.Empty,
            TimedOut: false,
            WasTruncated: false));
        var readinessResult = await readiness;

        Assert.True(readinessResult.IsReady);
        var image = Assert.Single(await first.ListImagesAsync());
        Assert.Equal(DockerImageStatus.Ready, image.Status);
        Assert.Equal(pullResult.Image.LastPulledAtUtc, image.LastPulledAtUtc);
        Assert.NotNull(image.LastPulledAtUtc);
    }

    [Fact]
    public async Task TimeoutOnlySavePreservesTheHostExecutableUntilExplicitlyCleared()
    {
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 1);
        var service = new DockerExecutionPresentationService(context, runner, new DockerImageCatalogService(context, runner));
        var path = Path.Combine(_root, "host-executable");
        await context.Settings.SetValueAsync(DockerCli.ExecutablePathConfigurationKey, path);

        var saved = await service.SaveSettingsAsync("417", null);
        Assert.True(saved.Success);
        Assert.Equal("417", await context.Settings.GetStoredValueAsync(DockerExecutionConfiguration.TimeoutKey));
        Assert.Equal(string.Empty, saved.DockerCliPath);
        Assert.Equal(path, await context.Settings.GetStoredValueAsync(DockerCli.ExecutablePathConfigurationKey));

        var portable = await service.SaveTimeoutAsync("419");
        Assert.True(portable.Success);
        Assert.Equal("419", portable.TimeoutSeconds);
        Assert.Null(portable.DockerCliPath);
        foreach (var invalid in new[] { null, "0", "86401", path })
        {
            var rejected = await service.SaveTimeoutAsync(invalid);
            Assert.False(rejected.Success);
            Assert.Null(rejected.DockerCliPath);
            Assert.Equal("docker.timeout.invalid", rejected.Error?.Code);
        }
        Assert.Equal("419", await context.Settings.GetStoredValueAsync(DockerExecutionConfiguration.TimeoutKey));
        Assert.Equal(path, await context.Settings.GetStoredValueAsync(DockerCli.ExecutablePathConfigurationKey));

        Assert.True((await service.SaveSettingsAsync("418", "")).Success);
        Assert.Null(await context.Settings.GetStoredValueAsync(DockerCli.ExecutablePathConfigurationKey));
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task PortableCatalogAndCommandsExcludeHostPathsAndHistoricalCliDiagnostics()
    {
        const string diagnostic = "host-only-diagnostic";
        const string first = "example/first:v1";
        const string second = "example/second:v1";
        var context = new CountingPackageContext(_root);
        var path = Path.Combine(_root, diagnostic);
        await context.Settings.SetValueAsync(DockerCli.ExecutablePathConfigurationKey, path);
        var runner = new SequencedDockerCliRunner(context, 4);
        var catalog = new DockerImageCatalogService(context, runner);
        await catalog.SaveImagesAsync([new DockerImageDefinition(first, DockerImageStatus.Failed, null, path)]);
        var service = new DockerExecutionPresentationService(context, runner, catalog);
        var native = await ReadAsync(service.GetSettingsAsync());
        Assert.Equal(path, native.DockerCliPath);
        Assert.Equal(path, Assert.Single(native.Images!).LastMessage);

        var portable = await ReadAsync(service.GetPortableSettingsAsync());
        Assert.Equal(native.CatalogRevision, portable.CatalogRevision);
        Assert.Equal(DockerImageStatus.Failed, Assert.Single(portable.Images!).Status);
        var added = await ReadAsync(service.AddImageAsync(second));
        Assert.Equal(2, added.Images!.Count);
        runner.Calls[0].Response.SetResult(new(1, path, false, false));
        var refreshed = await ReadAsync(service.RefreshImageAsync(second));
        Assert.Equal(DockerImageStatus.NotPulled, refreshed.Images!.Single(image => image.ImageReference == second).Status);
        Assert.Contains(diagnostic, (await catalog.ListImagesAsync()).Single(image => image.ImageReference == second).LastMessage);
        foreach (var response in new[] { portable, added, refreshed, await ReadAsync(service.DeleteImageAsync(second)) })
        {
            Assert.True(response.Success);
            Assert.Null(response.DockerCliPath);
            Assert.DoesNotContain(diagnostic, JsonSerializer.Serialize(response));
        }

        runner.Calls[1].Response.SetResult(new(0, path, false, false));
        runner.Calls[2].Response.SetResult(new(1, path, false, false));
        runner.Calls[3].Response.SetException(new DockerExecutionDomainException("docker.cli.failed", path, isTransient: true));
        var available = await service.TestDockerAsync();
        Assert.True(available.Success);
        Assert.DoesNotContain(diagnostic, available.Message);
        foreach (var code in new[] { "docker.command.failed", "docker.cli.failed" })
        {
            var failed = await service.TestDockerAsync();
            Assert.False(failed.Success);
            Assert.Equal(code, failed.Error!.Code);
            Assert.True(failed.Error.IsTransient);
            Assert.False(string.IsNullOrEmpty(failed.Error.CorrelationId));
            Assert.DoesNotContain(diagnostic, JsonSerializer.Serialize(failed));
        }
    }

    private static async Task<DockerExecutionOperationResponse> ReadAsync(ValueTask<SunderContent> pending)
    {
        await using var content = await pending;
        return await DockerPresentationContent.ReadAsync(content, default);
    }

    [Fact]
    public async Task WorkerPullSurvivesTheInitiatorAndAnotherPresentationSeesTheSameOperationAndResult()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 2);
        var catalog = new DockerImageCatalogService(context, runner);
        var first = new DockerExecutionPresentationService(context, runner, catalog);
        var other = new DockerExecutionPresentationService(context, runner, new DockerImageCatalogService(context, runner));
        const string image = "example/agent:v1";
        await catalog.AddImageAsync(image, token);
        await using var watch = other.WatchImagesAsync(token).GetAsyncEnumerator(token);
        Assert.True(await watch.MoveNextAsync());
        var before = watch.Current;
        using var initiator = new CancellationTokenSource();
        var ambient = new AsyncLocal<string?> { Value = "presentation" };
        runner.Ambient = ambient;
        var started = await ReadAsync(first.StartPullAsync(image, initiator.Token));
        var id = Assert.Single(started.Pulls!).Id;
        initiator.Cancel();
        await runner.Calls[0].Started.Task.WaitAsync(token);
        Assert.Null(runner.Calls[0].Ambient);
        Assert.True(await watch.MoveNextAsync());
        Assert.NotEqual(before, watch.Current);
        var duplicate = await ReadAsync(other.StartPullAsync("EXAMPLE/agent:v1", token));
        Assert.Equal(id, Assert.Single(duplicate.Pulls!).Id);
        var delete = await ReadAsync(other.DeleteImageAsync(image, token));
        Assert.Equal("docker.pull.active", delete.Error?.Code);
        Assert.False(runner.Calls[1].Started.Task.IsCompleted);

        runner.Calls[0].Response.SetResult(new(0, "", false, false));
        await runner.Calls[1].Started.Task.WaitAsync(token);
        runner.Calls[1].Response.SetResult(new(0, "", false, false));
        DockerExecutionOperationResponse result;
        do
        {
            Assert.True(await watch.MoveNextAsync());
            result = await ReadAsync(other.GetSettingsAsync(token));
        } while (result.Pulls!.Count != 0);
        Assert.Equal(DockerImageStatus.Ready, Assert.Single(result.Images!).Status);
        Assert.NotNull(result.Images![0].LastPulledAtUtc);
        Assert.Equal(2, runner.CallCount);
        Assert.Equal("example/agent:v1", runner.Calls[0].Reference);
        await new DockerPackageStorageValidation(context).StopAsync(token);
        Assert.False(await watch.MoveNextAsync());
    }

    [Fact]
    public async Task WorkerPullsAreBoundedSequentialAndCancellationCannotTargetAReplacement()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 2);
        var catalog = new DockerImageCatalogService(context, runner);
        var references = Enumerable.Range(0, DockerImagePullQueue.Capacity + 1).Select(i => $"example/agent:v{i}").ToArray();
        await catalog.SaveImagesAsync(references.Select(value =>
            new DockerImageDefinition(value, DockerImageStatus.NotPulled, null, null)), token);
        var first = await catalog.StartPullAsync(references[0], token);
        await runner.Calls[0].Started.Task.WaitAsync(token);
        var queued = new List<Guid>();
        foreach (var reference in references[1..^1]) queued.Add(await catalog.StartPullAsync(reference, token));
        var full = await Assert.ThrowsAsync<DockerExecutionDomainException>(() => catalog.StartPullAsync(references[^1], token));
        Assert.Equal("docker.pull.busy", full.Code);
        Assert.Equal(first, await catalog.StartPullAsync(references[0], token));
        Assert.Equal(queued, catalog.Pulls.Snapshot().Pulls.Where(pull => pull.Queued).Select(pull => pull.Id));
        foreach (var id in queued) Assert.True(catalog.Pulls.Cancel(id));
        var replacement = await catalog.StartPullAsync(references[1], token);
        Assert.NotEqual(queued[0], replacement);
        Assert.False(catalog.Pulls.Cancel(queued[0]));
        Assert.False(runner.Calls[1].Started.Task.IsCompleted);
        Assert.True(catalog.Pulls.Cancel(first));
        await runner.Calls[1].Started.Task.WaitAsync(token);
        Assert.Equal(references[1], runner.Calls[1].Reference);
        Assert.Equal(replacement, Assert.Single(catalog.Pulls.Snapshot().Pulls).Id);
        Assert.False(catalog.Pulls.Cancel(first));
        await new DockerPackageStorageValidation(context).StopAsync(token);
        Assert.Empty(catalog.Pulls.Snapshot().Pulls);
        Assert.Equal(2, runner.CallCount);
        Assert.All(await catalog.ListImagesAsync(token), image => Assert.Equal(DockerImageStatus.NotPulled, image.Status));
    }

    [Fact]
    public async Task PullFailuresDoNotStopTheQueueOrOverwriteANewerReadinessCheck()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 4);
        var catalog = new DockerImageCatalogService(context, runner);
        const string first = "example/first:1";
        const string second = "example/second:1";
        const string third = "example/third:1";
        foreach (var reference in new[] { first, second, third })
            await catalog.AddImageAsync(reference, token);
        await using var changes = catalog.Pulls.WatchAsync(token).GetAsyncEnumerator(token);
        Assert.True(await changes.MoveNextAsync());
        await catalog.StartPullAsync(first, token);
        await runner.Calls[0].Started.Task.WaitAsync(token);
        await catalog.StartPullAsync(second, token);
        var last = await catalog.StartPullAsync(third, token);
        var readiness = catalog.GetReadinessAsync(first, token);
        await runner.Calls[1].Started.Task.WaitAsync(token);
        runner.Calls[1].Response.SetResult(new(0, "", false, false));
        Assert.True((await readiness).IsReady);
        runner.Calls[0].Response.SetException(new IOException("private failure"));
        await runner.Calls[2].Started.Task.WaitAsync(token);
        runner.Calls[2].Response.SetException(new IOException("another private failure"));
        await runner.Calls[3].Started.Task.WaitAsync(token);

        // The slow subscriber should get one current snapshot after all of the changes.
        Assert.True(await changes.MoveNextAsync());
        var snapshot = catalog.Pulls.Snapshot();
        Assert.Equal(snapshot.Version, changes.Current);
        Assert.Equal(last, Assert.Single(snapshot.Pulls).Id);
        var results = await catalog.ListImagesAsync(token);
        Assert.Equal(DockerImageStatus.Ready, results.Single(row => row.ImageReference == first).Status);
        var failed = results.Single(row => row.ImageReference == second);
        Assert.Equal(DockerImageStatus.Failed, failed.Status);
        Assert.Equal("Docker image pull failed.", failed.LastMessage);
        await catalog.Pulls.StopAsync().WaitAsync(token);
        Assert.False(await changes.MoveNextAsync());
    }

    [Fact]
    public async Task CatalogReadCrossingAnUpdateRetainsItsOriginalChangeToken()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 0);
        var catalog = new DockerImageCatalogService(context, runner);
        var service = new DockerExecutionPresentationService(context, runner, catalog);
        await catalog.AddImageAsync("example/first:1", token);
        await using var changes = service.WatchImagesAsync(token).GetAsyncEnumerator(token);
        Assert.True(await changes.MoveNextAsync());
        var initial = changes.Current;
        context.State.BlockNextGet(DockerImageCatalogService.ImagesKey);
        var read = service.GetSettingsAsync(token);
        await context.State.BlockedGetEntered.WaitAsync(token);
        await catalog.AddImageAsync("example/second:1", token);
        context.State.ReleaseBlockedGet();
        await using var content = await read;
        var stale = await DockerPresentationContent.ReadAsync(content, token);
        Assert.Single(stale.Images!);
        Assert.Equal(initial, stale.ImageVersion);
        Assert.True(await changes.MoveNextAsync());
        Assert.NotEqual(initial, changes.Current);
        await using var latest = await service.GetSettingsAsync(token);
        var current = await DockerPresentationContent.ReadAsync(latest, token);
        Assert.Equal(changes.Current, current.ImageVersion);
        Assert.Equal(2, current.Images!.Count);
    }

    [Fact]
    public async Task RetirementDrainsANonCooperativePullAndDiscardsWaitingWork()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var context = new CountingPackageContext(_root);
        var runner = new SequencedDockerCliRunner(context, 1) { IgnoreCancellation = true };
        var catalog = new DockerImageCatalogService(context, runner);
        var lifecycle = new DockerPackageStorageValidation(context);
        await catalog.AddImageAsync("example/one:1", token);
        await catalog.AddImageAsync("example/two:1", token);
        await catalog.StartPullAsync("example/one:1", token);
        await runner.Calls[0].Started.Task.WaitAsync(token);
        await catalog.StartPullAsync("example/two:1", token);
        var drain = lifecycle.StopAsync(token);
        Assert.False(drain.IsCompleted);
        Assert.True(Assert.Single(catalog.Pulls.Snapshot().Pulls).Cancelling);
        var stopped = await Assert.ThrowsAsync<DockerExecutionDomainException>(() => catalog.StartPullAsync("example/two:1", token));
        Assert.Equal("docker.pull.stopping", stopped.Code);
        runner.Calls[0].Response.SetResult(new(0, "", false, false));
        await drain;
        Assert.Equal(1, runner.CallCount);
        Assert.Empty(catalog.Pulls.Snapshot().Pulls);
        Assert.All(await catalog.ListImagesAsync(token), image => Assert.Equal(DockerImageStatus.NotPulled, image.Status));
    }

    [Fact]
    public async Task RefreshImagesResponse_UsesImagesAndRevisionFromSameInterleavedSnapshot()
    {
        var context = new CountingPackageContext(_root);
        var runner = new ImmediateDockerCliRunner(context);
        var catalog = new DockerImageCatalogService(context, runner);
        await catalog.AddImageAsync("example/image:1.2.3");
        catalog.ImagesChanged += () => context.State.RunAfterNextGet(json =>
        {
            var state = JsonSerializer.Deserialize<DockerImageCatalogState>(json!, CatalogJsonOptions)!;
            var interleaved = new DockerImageCatalogState(
                state.SchemaVersion,
                checked(state.Revision + 1),
                [.. state.Images, new DockerImageDefinition(
                    "interleaved/image:2.0",
                    DockerImageStatus.NotPulled,
                    null,
                    "Interleaved mutation.")]);
            context.State.ReplaceValue(
                DockerImageCatalogService.ImagesKey,
                JsonSerializer.Serialize(interleaved, CatalogJsonOptions));
        });
        await using var content = await new DockerExecutionPresentationService(context, runner, catalog)
            .RefreshImagesAsync();
        var response = JsonSerializer.Deserialize<DockerExecutionOperationResponse>(
            await ReadContentAsync(content),
            PresentationJsonOptions) ?? throw new InvalidDataException("Docker presentation response was empty.");

        Assert.True(response.Success);
        Assert.Equal(3, response.CatalogRevision);
        Assert.Equal(
            ["example/image:1.2.3", "interleaved/image:2.0"],
            response.Images!.Select(image => image.ImageReference).ToArray());
    }

    [Theory]
    [InlineData("{ malformed", "docker.catalog.malformed")]
    [InlineData("{\"schemaVersion\":99,\"revision\":1,\"images\":[]}", "docker.catalog.unsupported-schema")]
    public async Task MalformedOrFutureCatalog_IsPreservedAndSurfacedWithoutRepairWrite(
        string json,
        string expectedCode)
    {
        var context = new CountingPackageContext(_root);
        await context.State.SetValueAsync(DockerImageCatalogService.ImagesKey, json);
        context.State.ResetWriteCount();
        var validation = new DockerPackageStorageValidation(context);

        var exception = await Assert.ThrowsAsync<DockerExecutionDomainException>(
            () => validation.StartAsync());

        Assert.Equal(expectedCode, exception.Code);
        Assert.Equal(json, await context.State.GetValueAsync(DockerImageCatalogService.ImagesKey));
        Assert.Equal(0, context.State.WriteCount);
    }

    [Theory]
    [InlineData("{\"schemaVersion\":3,\"revision\":1,\"images\":[],\"retentionPolicy\":\"keep\"}")]
    [InlineData("{\"schemaVersion\":3,\"revision\":1,\"images\":[{\"imageReference\":\"known/image:1.0\",\"status\":0,\"lastPulledAtUtc\":null,\"lastMessage\":null,\"sourceDigest\":\"keep\"}]}")]
    public async Task CurrentCatalog_UnknownRootOrImageDataBlocksMutationWithoutDroppingMetadata(string json)
    {
        var context = new CountingPackageContext(_root);
        await context.State.SetValueAsync(DockerImageCatalogService.ImagesKey, json);
        context.State.ResetWriteCount();
        var catalog = new DockerImageCatalogService(context);

        var exception = await Assert.ThrowsAsync<DockerExecutionDomainException>(
            () => catalog.AddImageAsync("new/image:2.0"));

        Assert.Equal("docker.catalog.unknown-data", exception.Code);
        Assert.Equal(json, await context.State.GetValueAsync(DockerImageCatalogService.ImagesKey));
        Assert.Equal(0, context.State.WriteCount);
    }

    [Theory]
    [InlineData("{\"Version\":1,\"Images\":[],\"RetentionPolicy\":\"keep\"}")]
    [InlineData("{\"Version\":1,\"Images\":[{\"ImageReference\":\"known/image:1.0\",\"Status\":0,\"LastPulledAtUtc\":null,\"LastMessage\":null,\"SourceDigest\":\"keep\"}]}")]
    public async Task OldCatalog_IsRejectedWithoutDroppingMetadata(string json)
    {
        var context = new CountingPackageContext(_root);
        await context.State.SetValueAsync(DockerImageCatalogService.ImagesKey, json);
        context.State.ResetWriteCount();

        var exception = await Assert.ThrowsAsync<DockerExecutionDomainException>(
            () => new DockerPackageStorageValidation(context).EnsureAsync());

        Assert.Equal("docker.catalog.malformed", exception.Code);
        Assert.Equal(json, await context.State.GetValueAsync(DockerImageCatalogService.ImagesKey));
        Assert.Equal(0, context.State.WriteCount);
    }

    [Fact]
    public async Task StateInitialization_UnknownWorkspaceDataFailsClosedAndPreservesDocument()
    {
        var context = new CountingPackageContext(_root);
        var key = DockerExecutionWorkspaceConfigService.BuildKey("unknown-data");
        const string json = "{\"schemaVersion\":3,\"imageReference\":\"known:1.0\",\"unknownPolicy\":true}";
        await context.State.SetValueAsync(key, json);
        context.State.ResetWriteCount();

        var validation = new DockerPackageStorageValidation(context);
        var exception = await Assert.ThrowsAsync<DockerExecutionDomainException>(
            () => validation.StartAsync());

        Assert.Equal("docker.workspace-config.unknown-data", exception.Code);
        Assert.Equal(json, await context.State.GetValueAsync(key));
        Assert.Equal(0, context.State.WriteCount);
    }

    [Fact]
    public async Task StartAsync_InternalSemanticFailureRemainsStartupFatal()
    {
        var context = new CountingPackageContext(_root);
        context.State.ListFailure = new IOException("injected internal failure");

        var exception = await Assert.ThrowsAsync<IOException>(
            () => new DockerPackageStorageValidation(context).StartAsync());

        Assert.Equal("injected internal failure", exception.Message);
    }

    [Fact]
    public async Task FutureWorkspaceDataFailsClosedAndIsPreserved()
    {
        var context = new CountingPackageContext(_root);
        var key = DockerExecutionWorkspaceConfigService.BuildKey("future-data");
        const string json = "{\"schemaVersion\":99,\"futurePolicy\":true}";
        await context.State.SetValueAsync(key, json);
        context.State.ResetWriteCount();

        var exception = await Assert.ThrowsAsync<DockerExecutionDomainException>(
            () => new DockerPackageStorageValidation(context).EnsureAsync());

        Assert.Equal("docker.workspace-config.unsupported-schema", exception.Code);
        Assert.Equal(json, await context.State.GetValueAsync(key));
        Assert.Equal(0, context.State.WriteCount);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"two\"")]
    public async Task StateInitialization_MalformedWorkspaceSchemaIsTypedAndPreserved(
        string schemaVersion)
    {
        var context = new CountingPackageContext(_root);
        var key = DockerExecutionWorkspaceConfigService.BuildKey("malformed-schema");
        var json = $"{{\"schemaVersion\":{schemaVersion}}}";
        await context.State.SetValueAsync(key, json);
        context.State.ResetWriteCount();

        var validation = new DockerPackageStorageValidation(context);
        var exception = await Assert.ThrowsAsync<DockerExecutionDomainException>(
            () => validation.StartAsync());

        Assert.Equal("docker.workspace-config.malformed", exception.Code);
        Assert.Equal(json, await context.State.GetValueAsync(key));
        Assert.Equal(0, context.State.WriteCount);
    }

    [Theory]
    [InlineData("allowedRoots", "[]")]
    [InlineData("hostRoots", "{}")]
    [InlineData("defaultWorkingDirectory", "\"/workspace\"")]
    public async Task WorkspaceReadsRejectOldPathShapesEvenAfterInitialization(string property, string value)
    {
        var context = new CountingPackageContext(_root);
        var service = new DockerExecutionWorkspaceConfigService(context);
        await service.SaveConfigAsync("binding", new DockerExecutionWorkspaceConfig("image:1.0", null, "/bin/sh", ["/bin"]));
        var current = await service.GetConfigAsync("binding");
        Assert.Equal("image:1.0", current.ImageReference);
        Assert.Equal("/bin", Assert.Single(current.PathEntries!));

        var key = DockerExecutionWorkspaceConfigService.BuildKey("binding");
        var json = $"{{\"schemaVersion\":3,\"{property}\":{value}}}";
        await context.State.SetValueAsync(key, json);
        context.State.ResetWriteCount();

        var failure = await Assert.ThrowsAsync<DockerExecutionDomainException>(() => service.GetConfigAsync("binding"));
        Assert.Equal("docker.workspace-config.unknown-data", failure.Code);
        await Assert.ThrowsAsync<DockerExecutionDomainException>(() => new DockerPackageStorageValidation(context).StartAsync());
        Assert.Equal(json, await context.State.GetValueAsync(key));
        Assert.Equal(0, context.State.WriteCount);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static async Task<byte[]> ReadContentAsync(SunderContent content)
    {
        await using var stream = await content.OpenReadAsync();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private sealed class CountingPackageContext
        : IPackageContext
    {
        private readonly string _root;

        internal CountingPackageContext(string root)
        {
            _root = root;
            Directory.CreateDirectory(root);
            State = new CountingKeyValueStore();
            SettingsStore = new InMemorySettings();
            Storage = new TestStorageContext(root, State);
        }

        public string PackageId => "test.docker";

        public string Version => "1.0.0";

        public string ContentRootPath => _root;

        public IPackageStorageContext Storage { get; }

        public IPackageSettings Settings => SettingsStore;

        public InMemorySettings SettingsStore { get; }

        public IPackageSecrets Secrets { get; } = new InMemoryPackageSecrets();

        public IPackageLogging Logging => NullPackageLogging.Instance;

        internal CountingKeyValueStore State { get; }
    }

    private sealed class TestStorageContext(string root, IPackageKeyValueStore state)
        : IPackageStorageContext
    {
        public IPackageFileStore Files { get; } = new TestPackageFileStoreBase(Path.Combine(root, "files"));

        public IPackageKeyValueStore State { get; } = state;

        public IPackageRoleLocalWorkspace RoleLocalWorkspace { get; } = new TestPackageRoleLocalWorkspace(root);
    }

    private sealed class CountingKeyValueStore : IPackageKeyValueStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);
        private Action<string?>? _afterNextGet;
        private string? _blockedGetKey;
        private readonly TaskCompletionSource _blockedGetEntered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseBlockedGet = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCount;

        internal int WriteCount => Volatile.Read(ref _writeCount);

        internal Exception? ListFailure { get; set; }

        internal Task BlockedGetEntered => _blockedGetEntered.Task;

        internal void ResetWriteCount() => Interlocked.Exchange(ref _writeCount, 0);

        internal void RunAfterNextGet(Action<string?> callback)
            => Interlocked.Exchange(ref _afterNextGet, callback);

        internal void BlockNextGet(string key)
            => Interlocked.Exchange(ref _blockedGetKey, key);

        internal void ReleaseBlockedGet() => _releaseBlockedGet.TrySetResult();

        internal void ReplaceValue(string key, string value)
        {
            _values[key] = value;
            Interlocked.Increment(ref _writeCount);
        }

        public async Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = _values.GetValueOrDefault(key);
            Interlocked.Exchange(ref _afterNextGet, null)?.Invoke(value);
            var blockedKey = Volatile.Read(ref _blockedGetKey);
            if (string.Equals(blockedKey, key, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _blockedGetKey, null, blockedKey) == blockedKey)
            {
                _blockedGetEntered.TrySetResult();
                await _releaseBlockedGet.Task.WaitAsync(cancellationToken);
            }
            return value;
        }

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values[key] = value;
            Interlocked.Increment(ref _writeCount);
            return Task.CompletedTask;
        }

        public Task<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_values.ContainsKey(key));
        }

        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values.TryRemove(key, out _);
            Interlocked.Increment(ref _writeCount);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListKeysAsync(
            string? prefix = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ListFailure is not null)
            {
                throw ListFailure;
            }
            IReadOnlyList<string> keys = _values.Keys
                .Where(key => prefix is null || key.StartsWith(prefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult(keys);
        }
    }

    internal sealed class InMemorySettings : IPackageSettings
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
            => GetStoredValueAsync(key, cancellationToken);

        public Task<string?> GetStoredValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_values.GetValueOrDefault(key));
        }

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingDockerCliRunner(IPackageContext context) : DockerCliRunner(context)
    {
        internal TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<string> ResolveEndpointAsync(CancellationToken cancellationToken)
            => Task.FromResult("unix:///var/run/docker.sock");

        protected override async Task<DockerCliRunResult> RunCoreAsync(
            IReadOnlyList<string> args,
            int timeoutSeconds,
            CancellationToken cancellationToken,
            string? standardInput = null,
            IProgress<string>? progress = null)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new DockerCliRunResult(0, string.Empty, TimedOut: false, WasTruncated: false);
        }
    }

    private sealed class ImmediateDockerCliRunner(IPackageContext context) : DockerCliRunner(context)
    {
        protected override Task<string> ResolveEndpointAsync(CancellationToken cancellationToken)
            => Task.FromResult("unix:///var/run/docker.sock");

        protected override Task<DockerCliRunResult> RunCoreAsync(
            IReadOnlyList<string> args,
            int timeoutSeconds,
            CancellationToken cancellationToken,
            string? standardInput = null,
            IProgress<string>? progress = null)
            => Task.FromResult(new DockerCliRunResult(
                0,
                string.Empty,
                TimedOut: false,
                WasTruncated: false));
    }

    private sealed class SequencedDockerCliRunner(IPackageContext context, int callCount) : DockerCliRunner(context)
    {
        private int _callIndex;
        internal int CallCount => Volatile.Read(ref _callIndex);
        internal bool IgnoreCancellation { get; init; }
        internal AsyncLocal<string?>? Ambient { get; set; }

        internal PendingDockerCall[] Calls { get; } = Enumerable.Range(0, callCount)
            .Select(_ => new PendingDockerCall())
            .ToArray();

        protected override Task<string> ResolveEndpointAsync(CancellationToken cancellationToken)
            => Task.FromResult("unix:///var/run/docker.sock");

        protected override async Task<DockerCliRunResult> RunCoreAsync(
            IReadOnlyList<string> args,
            int timeoutSeconds,
            CancellationToken cancellationToken,
            string? standardInput = null,
            IProgress<string>? progress = null)
        {
            var call = Calls[Interlocked.Increment(ref _callIndex) - 1];
            call.Ambient = Ambient?.Value;
            call.Reference = args[^1];
            call.Started.TrySetResult();
            return await call.Response.Task.WaitAsync(IgnoreCancellation ? CancellationToken.None : cancellationToken);
        }
    }

    private sealed class PendingDockerCall
    {
        internal string? Reference { get; set; }
        internal string? Ambient { get; set; }

        internal TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<DockerCliRunResult> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
