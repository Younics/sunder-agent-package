extern alias BuilderApp;
extern alias BuilderWorker;

using System.Text.Json;
using BuilderApp::Sunder.Package.Agent.Builder;
using Sunder.Package.Agent.TestSupport;
using Sunder.Sdk.Rpc;
using Xunit;
using Worker = BuilderWorker::Sunder.Package.Agent.Builder;

namespace Sunder.Package.Agent.Tests;

public sealed partial class BuilderServiceTests
{
    [Theory]
    [InlineData("build", true)]
    [InlineData("archive", true)]
    [InlineData("archive", false)]
    public async Task PairedRequestRequiresOneLocalDecisionAndKeepsTheReviewedSource(string operation, bool approve)
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("notes");
        var source = row.Inspection;
        var request = SetRequest(fixture.Backend, row, operation);
        var decisions = 0;
        fixture.Backend.Review = (backendId, key, selected, decision) =>
        {
            Assert.Equal(fixture.Backend.BackendId, backendId);
            Assert.Equal(BuilderBookmarks.Identity(row.ToRecord()), key);
            Assert.Equal(request, selected);
            Assert.Equal(approve, decision);
            Interlocked.Increment(ref decisions);
            return Task.CompletedTask;
        };
        await fixture.Model.RefreshRequestsAsync();
        Assert.True(row.CanApprove);
        Assert.Empty(fixture.Backend.Starts);
        await Task.WhenAll(fixture.Model.ReviewRequestAsync(row, approve), fixture.Model.ReviewRequestAsync(row, approve));
        Assert.Equal(1, decisions);
        Assert.False(row.HasRequest);
        Assert.False(row.HasSession);
        if (approve)
        {
            var start = Assert.Single(fixture.Backend.Starts);
            Assert.Equal(operation, start.Operation);
            Assert.Equal(source, start.Expected);
            Assert.Equal(fixture.Backend.BackendId, start.BackendId);
        }
        else Assert.Empty(fixture.Backend.Starts);
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("uncertain")]
    [InlineData("edited")]
    [InlineData("stale-source")]
    public async Task PairedReviewCannotRetargetTheJobOrReplayAnUncertainDecision(string scenario)
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("notes");
        SetRequest(fixture.Backend, row, "build");
        var decisions = 0;
        fixture.Backend.Review = (_, _, _, _) =>
        {
            Interlocked.Increment(ref decisions);
            if (scenario == "uncertain") throw new IOException("Decision receipt lost.");
            fixture.Backend.BackendId = new('b', 32);
            return Task.CompletedTask;
        };
        await fixture.Model.RefreshRequestsAsync();
        if (scenario == "edited") row.EditedDisplayName = "Changed";
        if (scenario == "stale-source") row.ApplyInspection(row.Inspection! with { SourceRevision = "other" });
        await fixture.Model.ReviewRequestAsync(row, true);
        Assert.Equal(scenario is "edited" or "stale-source" ? 0 : 1, decisions);
        Assert.Empty(fixture.Backend.Starts);
        Assert.False(row.HasSession);
    }

    private static BuilderBuildRequest SetRequest(BuilderUiBackend backend, BuilderProjectViewModel row, string operation)
    {
        var request = new BuilderBuildRequest(Guid.NewGuid().ToString("N"), operation, "pending", DateTimeOffset.UtcNow.AddMinutes(10));
        backend.Catalog = new(backend.BackendId, null, null, null,
            [new(BuilderBookmarks.Identity(row.ToRecord()), row.DisplayName, row.PackageId, row.Kind, false, null, null, request)]);
        return request;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PairedRefreshCannotRestoreAnOlderOrResolvedReview(bool duringDecision)
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("notes");
        var original = SetRequest(fixture.Backend, row, "archive");
        var stale = fixture.Backend.Catalog!;
        await fixture.Model.RefreshRequestsAsync();
        var resolving = BuilderUiFixture.Signal();
        var complete = BuilderUiFixture.Signal();
        fixture.Backend.Review = async (_, _, request, _) =>
        {
            Assert.Equal(original, request);
            resolving.TrySetResult();
            await complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };
        var decision = duringDecision ? fixture.Model.ReviewRequestAsync(row, false) : Task.CompletedTask;
        if (duringDecision) await resolving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var started = BuilderUiFixture.Signal();
        var result = new TaskCompletionSource<BuilderPairedProjects>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Backend.ReadCatalog = token =>
        {
            started.TrySetResult();
            return result.Task.WaitAsync(token);
        };
        var refresh = fixture.Model.RefreshRequestsAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Backend.ReadCatalog = null;
        complete.TrySetResult();
        await decision;
        if (!duringDecision)
        {
            SetRequest(fixture.Backend, row, "build");
            await fixture.Model.RefreshRequestsAsync();
        }
        result.SetResult(stale);
        await refresh;
        Assert.Equal(duringDecision ? null : "build", row.Review?.Request.Operation);
        Assert.Empty(fixture.Backend.Starts);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("archive")]
    public async Task PairedApprovalNeedsTheRequestedOutputAndNeverReplaysStart(string operation)
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("notes");
        SetRequest(fixture.Backend, row, operation);
        fixture.Backend.Review = (_, _, _, _) => Task.CompletedTask;
        fixture.Backend.LoseFirstStartResponse = true;
        fixture.Backend.Result = job => BuilderUiBackend.Snapshot(job, "succeeded");
        await fixture.Model.RefreshRequestsAsync();
        await fixture.Model.ReviewRequestAsync(row, true);
        Assert.Single(fixture.Backend.Starts);
        Assert.Contains("did not return", row.ErrorMessage);
        Assert.False(row.HasSession);
        Assert.Empty(ReadJournal(fixture.JournalStorage).GetProperty("pending").EnumerateArray());
        Assert.Single(ReadJournal(fixture.JournalStorage).GetProperty("completed").EnumerateArray());
    }

    [Fact]
    public async Task PairedApprovalNeverBypassesTheLocalJournal()
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("notes");
        SetRequest(fixture.Backend, row, "build");
        fixture.Backend.Review = (_, _, _, _) => Task.CompletedTask;
        fixture.JournalStorage.Bytes = "{broken"u8.ToArray();
        await fixture.Model.RefreshRequestsAsync();
        await fixture.Model.ReviewRequestAsync(row, true);
        Assert.True(row.HasError);
        Assert.Empty(fixture.Backend.Starts);
        Assert.Equal(0, fixture.JournalStorage.Writes);
        Assert.Equal("{broken"u8.ToArray(), fixture.JournalStorage.Bytes);
    }

    [Fact]
    public async Task PairedApprovalWaitsForUnconfirmedDevelopmentOwnerRelease()
    {
        await using var fixture = new BuilderUiFixture();
        var row = await fixture.OpenAsync("notes");
        await fixture.Model.LoadSelectedProjectAsync();
        var session = Assert.Single(fixture.Development.Sessions);
        session.BeforeDispose = () => Task.FromException(new IOException("Retry unload."));
        try
        {
            await fixture.Model.UnloadSelectedProjectAsync();
            Assert.Equal("Release unconfirmed", row.LoadStateText);
            var request = SetRequest(fixture.Backend, row, "archive");
            var decisions = 0;
            fixture.Backend.Review = (_, _, _, _) => { decisions++; return Task.CompletedTask; };
            await fixture.Model.RefreshRequestsAsync();
            Assert.False(row.CanApprove);
            await fixture.Model.ReviewRequestAsync(row, true);
            Assert.Equal(request, row.Review?.Request);
            Assert.Equal(0, decisions);
            Assert.DoesNotContain(fixture.Backend.Starts, job => job.Operation == "archive");
        }
        finally { session.BeforeDispose = null; }
        await fixture.Model.UnloadSelectedProjectAsync();
        Assert.True(row.CanApprove);
    }

    [Fact]
    public async Task PairedCancellationWhileWaitingForBookmarksLeavesNoRequest()
    {
        var queue = new Worker.BuilderBuildRequests(new ManualTimeProvider());
        var row = Assert.Single(Worker.BuilderBookmarks.Read(BuilderBookmarks.Write([Record("demo")])));
        var key = Worker.BuilderBookmarks.Identity(row);
        var gate = new TaskCompletionSource<IReadOnlyList<Worker.BuilderProjectRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = queue.ReadAsync(() => gate.Task, () => null, default);
        using var cancelled = new CancellationTokenSource();
        var reads = 0;
        Task<IReadOnlyList<Worker.BuilderProjectRecord>> Load()
        {
            reads++;
            return gate.Task;
        }
        var pending = queue.ReadAsync(Load, () => null, cancelled.Token, key, "build");
        cancelled.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(0, reads);
        }
        finally { gate.TrySetResult([row]); }
        Assert.Null(Assert.Single(await reading).Request);
        Assert.Null(Assert.Single(await queue.ReadAsync(Load, () => null, default)).Request);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task PairedRequestsSerializeContendersAndRespectTheCatalogAndPendingLimits()
    {
        var bookmarks = Enumerable.Range(0, 256).Select(i => Record("row" + i)).ToArray();
        var context = new BuilderStateContext { Value = BuilderBookmarks.Write(bookmarks) };
        await using var runtime = new Worker.BuilderRuntimeService(context);
        Task<BuilderPairedProjects> Read() => BuilderContent.ReadAsync<BuilderPairedProjects>(runtime.PairedProjectsAsync(), default).AsTask();
        var catalog = await Read();
        Assert.Equal(256, catalog.Projects.Length);
        var key = catalog.Projects[0].Key;
        var backend = catalog.BackendId;
        var start = BuilderUiFixture.Signal();
        var contenders = Enumerable.Range(0, 8).Select(async _ =>
        {
            await start.Task;
            try { await runtime.RequestBuildAsync(backend, key, "build"); return "accepted"; }
            catch (SunderRpcException error) { return error.Error.Code; }
        }).ToArray();
        start.SetResult();
        var outcomes = await Task.WhenAll(contenders);
        Assert.Single(outcomes, value => value == "accepted");
        Assert.Equal(7, outcomes.Count(value => value == "agent.builder.busy"));
        foreach (var row in catalog.Projects.Skip(1).Take(63))
            await runtime.RequestBuildAsync(backend, row.Key, "build");
        var next = catalog.Projects[64].Key;
        Assert.Equal("agent.builder.busy", (await Assert.ThrowsAsync<SunderRpcException>(
            () => runtime.RequestBuildAsync(backend, next, "archive").AsTask())).Error.Code);
        var full = await Read();
        Assert.False(full.Projects[64].CanRequest);
        await runtime.ResolveRequestAsync(backend, key, "build", full.Projects[0].Request!.Id, false);
        Assert.True((await Read()).Projects[64].CanRequest);
        await runtime.RequestBuildAsync(backend, next, "archive");
        context.Value = BuilderBookmarks.Write([.. bookmarks, Record("overflow")]);
        Assert.Equal("agent.builder.operation-failed", (await Assert.ThrowsAsync<SunderRpcException>(() => Read())).Error.Code);
    }

    [Fact]
    public async Task PairedProjectsUseNativeBookmarksWithoutFilesToolsOrJobAdmission()
    {
        var context = new BuilderStateContext();
        var store = new BuilderProjectStore(context);
        var bookmark = Record("private-row") with
        {
            DisplayName = "Demo", PackageId = "example.demo",
            Installation = BuilderUiFixture.Sdk() with { HealthError = "private-diagnostic", ExecutablePath = "private-executable" },
        };
        await store.SaveAsync([bookmark]);
        var original = context.Value;
        await using var runtime = new Worker.BuilderRuntimeService(context);
        Task<BuilderPairedProjects> Read() => BuilderContent.ReadAsync<BuilderPairedProjects>(runtime.PairedProjectsAsync(), default).AsTask();
        var catalog = await Read();
        var project = Assert.Single(catalog.Projects);
        Assert.True(project.CanRequest);
        Assert.Equal("11.0.201", catalog.DotnetSdk);
        Assert.Equal("11.0.100", project.LastSdk);
        Assert.Equal(BuilderBookmarks.Identity(bookmark), project.Key);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(catalog));
        Assert.Null(project.Activity);
        var backend = catalog.BackendId;
        var key = project.Key;
        foreach (var operation in new[] { "load", "hotreload", "save-metadata", "ensure-sdk", "create", "setup", "Build" })
            Assert.Equal("agent.builder.invalid-request", (await Assert.ThrowsAsync<SunderRpcException>(
                () => runtime.RequestBuildAsync(backend, key, operation).AsTask())).Error.Code);
        await runtime.RequestBuildAsync(backend, key, "archive");
        var request = Assert.Single((await Read()).Projects).Request!;
        Assert.Equal("pending", request.State);
        Assert.Equal("agent.builder.busy", (await Assert.ThrowsAsync<SunderRpcException>(
            () => runtime.RequestBuildAsync(backend, key, "build").AsTask())).Error.Code);
        await Assert.ThrowsAsync<SunderRpcException>(() => runtime.ResolveRequestAsync(backend, key, "build", request.Id, true).AsTask());
        await Assert.ThrowsAsync<SunderRpcException>(() => runtime.ResolveRequestAsync(backend, key, "archive", null!, true).AsTask());
        await runtime.ResolveRequestAsync(backend, key, "archive", request.Id, true);
        await Assert.ThrowsAsync<SunderRpcException>(() => runtime.ResolveRequestAsync(backend, key, "archive", request.Id, true).AsTask());
        var resolved = Assert.Single((await Read()).Projects);
        Assert.Equal("approved", resolved.Request?.State);
        Assert.Null(resolved.Activity);
        Assert.Equal(original, context.Value);

        await runtime.RequestBuildAsync(backend, key, "build");
        var pending = Assert.Single((await Read()).Projects).Request!;
        await store.SaveAsync([bookmark with { EntryPoint = Path.ChangeExtension(bookmark.EntryPoint, ".other.csproj") }]);
        await Assert.ThrowsAsync<SunderRpcException>(() => runtime.ResolveRequestAsync(backend, key, "build", pending.Id, true).AsTask());
        Assert.Null(Assert.Single((await Read()).Projects).Request);
        await using var replacement = new Worker.BuilderRuntimeService(context);
        Assert.Equal("agent.builder.backend-changed", (await Assert.ThrowsAsync<SunderRpcException>(
            () => replacement.RequestBuildAsync(backend, key, "archive").AsTask())).Error.Code);
        context.Value = "{\"version\":2,\"projects\":[\"private-diagnostic\"]}";
        var failure = await Assert.ThrowsAsync<SunderRpcException>(() => Read());
        Assert.Equal("agent.builder.operation-failed", failure.Error.Code);
        Assert.DoesNotContain("private", failure.Error.Message);
    }

    [Fact]
    public async Task PairedRequestsExpireAndCannotBeReboundAfterReplacement()
    {
        var clock = new ManualTimeProvider();
        var queue = new Worker.BuilderBuildRequests(clock);
        var row = Assert.Single(Worker.BuilderBookmarks.Read(BuilderBookmarks.Write([Record("demo")])));
        Task<Worker.BuilderPairedProject[]> Read(string? key = null, string? request = null)
            => queue.ReadAsync(() => Task.FromResult<IReadOnlyList<Worker.BuilderProjectRecord>>([row]),
                () => null, default, key, "build", request);
        var key = Worker.BuilderBookmarks.Identity(row);
        var first = Assert.Single(await Read(key)).Request!;
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(Assert.Single(await Read()).Request);
        var next = Assert.Single(await Read(key)).Request!;
        Assert.NotEqual(first.Id, next.Id);
        await Assert.ThrowsAsync<ArgumentException>(() => Read(key, first.Id));
        Assert.Equal("declined", Assert.Single(await Read(key, next.Id)).Request?.State);
    }
}
