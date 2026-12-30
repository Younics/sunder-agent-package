using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using static Sunder.Package.Agent.Tests.DurableRunTestScope;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.HistorySearch;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.TestSupport;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Worker;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class AgentRuntimeStartupServiceTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task IdleDispatcher_BoundsRecoveryScansAndWakesForWorkOrShutdown()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        using var signal = new AgentDispatcherSignal(clock);
        using var stop = new CancellationTokenSource();
        var active = TimeSpan.FromMilliseconds(250);
        Assert.Equal(active, signal.Interval);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(TimeSpan.FromSeconds(4), signal.Interval);
        var waiting = signal.WaitAsync(stop.Token);
        Assert.False(waiting.IsCompleted);
        signal.Wake();
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(active, signal.Interval);

        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.Equal(TimeSpan.FromSeconds(2), signal.Interval);
        signal.RecordActivity();
        Assert.Equal(active, signal.Interval);
        clock.Advance(TimeSpan.FromMinutes(1));
        signal.Wake();
        signal.Wake();
        await signal.WaitAsync(stop.Token);
        var blocked = signal.WaitAsync(stop.Token);
        Assert.False(blocked.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledStopWaiter_LeavesWorkerAndActiveRunsOwnedUntilBothDrain(bool failCallback)
    {
        using var signal = new AgentDispatcherSignal();
        var workerExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainingRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentRuntimeWorkerCancellation? lifetime = new();
        var token = lifetime.Token;
        var callbackFailure = new InvalidOperationException("Cancellation callback failed.");
        using var registration = token.Register(() =>
        {
            if (failCallback) throw callbackFailure;
        });
        var callbacks = lifetime.CancelAsync();
        Assert.Same(callbacks, lifetime.CancelAsync());
        Task? worker = workerExited.Task;
        using var waiter = new CancellationTokenSource();
        var stopped = signal.StopAsync(ref lifetime, ref worker, waiter.Token, () =>
        {
            drainingRuns.SetResult();
            return runs.Task;
        });
        Assert.True(token.IsCancellationRequested);
        waiter.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);
        var disposal = signal.StopAsync(ref lifetime, ref worker, CancellationToken.None);
        Assert.False(disposal.IsCompleted);
        Assert.True(signal.IsDraining);
        Assert.False(drainingRuns.Task.IsCompleted);
        workerExited.SetCanceled(token);
        await drainingRuns.Task.WaitAsync(TestTimeout);
        Assert.False(disposal.IsCompleted);
        runs.SetResult();
        if (failCallback)
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => disposal.WaitAsync(TestTimeout));
            Assert.Same(callbackFailure, Assert.Single(failure.InnerExceptions));
        }
        else await disposal.WaitAsync(TestTimeout);
        Assert.False(signal.IsDraining);
    }

    [Fact]
    public async Task WorkerActivation_PersistedNonImageToolPayloadsDoNotPreventGenerationCommit()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = RegressionTestRuntime.Create(scope.Context);
        var sessions = provider.GetRequiredService<AgentSessionService>();
        var workspace = provider.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Existing tool history");
        var session = sessions.CreateSession("Existing tool history", workspaceId: workspace.WorkspaceId);
        var payloads = new[] { "[]", "[{}]", "\"legacy text result\"", "42", "true", "null" };
        var turns = payloads.Select((payload, index) => sessions.AppendToolResultTurn(session.SessionId,
            "legacy-" + index, "legacy.tool", "{}", "Original receipt", "Original summary", payload,
            null, false, false, null, null)).ToArray();
        var lifecycle = new AgentWorkerLifecycle(provider);
        lifecycle.CommitGeneration(new PackageRuntimeGeneration(Guid.NewGuid(), 1));

        await lifecycle.ActivateAsync(static (_, _, _) => ValueTask.CompletedTask, CancellationToken.None)
            .AsTask().WaitAsync(TestTimeout);

        Assert.True(provider.GetRequiredService<AgentBackgroundWorkService>().IsRunning);
        Assert.Empty(provider.GetRequiredService<AgentLocalStore>().ListReferencedAttachmentPaths());
        for (var index = 0; index < turns.Length; index++)
        {
            var item = Assert.Single(sessions.GetTurn(turns[index].TurnId)!.Items);
            Assert.Equal(payloads[index], item.StructuredPayloadJson);
            Assert.Equal("Original receipt", item.TextContent);
        }
        await lifecycle.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WorkerActivation_DoesNotWaitForPreActivationCatalogDiscovery()
    {
        using var scope = RegressionTestPackageScope.Create();
        var client = new BlockingActivationRpcClient();
        await using var provider = RegressionTestRuntime.Create(scope.Context, client);
        var lifecycle = new AgentWorkerLifecycle(provider);
        lifecycle.CommitGeneration(new PackageRuntimeGeneration(Guid.NewGuid(), 1));

        await lifecycle.ActivateAsync(
                static (_, _, _) => ValueTask.CompletedTask,
                CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(provider.GetRequiredService<AgentBackgroundWorkService>().IsRunning);
        await lifecycle.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WorkerActivation_NewerHostGenerationSupersedesPriorLeaseBeforeOwnedWorkersRun()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = RegressionTestRuntime.Create(scope.Context);
        var lifecycle = new AgentWorkerLifecycle(provider);
        var store = provider.GetRequiredService<AgentLocalStore>();
        var oldEpoch = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Assert.True(store.TryCommitRuntimeGeneration(
            new PackageRuntimeGeneration(oldEpoch, 1),
            GetCurrentProcessIdentity(),
            expectedCurrentEpoch: null,
            now,
            now.AddMinutes(5)));
        var candidate = new PackageRuntimeGeneration(Guid.NewGuid(), 2);
        lifecycle.CommitGeneration(candidate);

        var activation = lifecycle.ActivateAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            CancellationToken.None).AsTask();
        await activation.WaitAsync(TestTimeout);

        Assert.Equal(candidate.ActivationId, store.OwnedRuntimeGeneration);
        Assert.True(provider.GetRequiredService<AgentBackgroundWorkService>().IsRunning);
        Assert.Equal("Expired", ExecuteString(
            store.DatabasePath,
            $"SELECT Status FROM AgentRuntimeGenerations WHERE Epoch = '{oldEpoch}';"));
        await lifecycle.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("record")]
    [InlineData("throw")]
    [InlineData("hang")]
    [InlineData("block")]
    public async Task WorkerActivation_GenerationCommitFailureRejectsCandidateAndUnwindsStartup(string loggingBehavior)
    {
        using var scope = RegressionTestPackageScope.Create();
        var events = new RecordingPackageEventLogger();
        var logging = new StartupFailureLogging(events, loggingBehavior);
        var context = new RegressionTestPackageContext(scope.RootPath, logging);
        await using var provider = RegressionTestRuntime.Create(context);
        var workers = new object[]
        {
            provider.GetRequiredService<HistorySearchIndexingService>(),
            provider.GetRequiredService<AgentRunDispatcher>(),
            provider.GetRequiredService<AgentLifecycleDispatcher>(),
            provider.GetRequiredService<AgentSessionCleanupDispatcher>(),
            provider.GetRequiredService<AgentBackgroundWorkService>(),
        };
        logging.BeforeFailureEmission = () => workers.All(worker =>
            // Completed drains may already have cleared their lifetime fields.
            worker.GetType().GetField("_lifetime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker)
                is not AgentRuntimeWorkerCancellation { IsCancellationRequested: false });
        // The last dispatcher fails after history, cleanup and lifecycle services have started.
        await provider.GetRequiredService<AgentRunDispatcher>().DisposeAsync();
        var lifecycle = new AgentWorkerLifecycle(provider);
        lifecycle.CommitGeneration(new PackageRuntimeGeneration(Guid.NewGuid(), 1));
        var faultReported = false;

        var activation = Task.Run(() => lifecycle.ActivateAsync(
            (_, _, _) =>
            {
                faultReported = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask());
        ObjectDisposedException exception;
        try
        {
            exception = await Assert.ThrowsAsync<ObjectDisposedException>(() => activation.WaitAsync(TestTimeout));
        }
        finally
        {
            logging.Release();
            try
            {
                await activation.WaitAsync(TestTimeout);
            }
            catch (ObjectDisposedException)
            {
                // The original activation failure is asserted above.
            }
        }

        Assert.Contains(nameof(AgentRunDispatcher), exception.Message, StringComparison.Ordinal);
        Assert.True(logging.WorkersCancelledBeforeEmission);
        Assert.False(faultReported);
        Assert.Null(provider.GetRequiredService<AgentLocalStore>().OwnedRuntimeGeneration);
        Assert.False(provider.GetRequiredService<AgentBackgroundWorkService>().IsRunning);
        var diagnostic = Assert.Single(events.Events, value => value.EventName == "runtime.generation.startup-failed");
        Assert.Equal(PackageLogLevel.Error, diagnostic.Level);
        Assert.Equal("background-workers", diagnostic.Attributes["runtime.startup.phase"]);
        Assert.Equal(typeof(ObjectDisposedException).FullName, diagnostic.Attributes["exception.type"]);
        Assert.Matches("^[a-f0-9]{64}$", Assert.IsType<string>(diagnostic.Attributes["exception.fingerprint"]));
        Assert.Null(diagnostic.Exception);
        Assert.DoesNotContain(exception.Message, JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
    }

    private sealed class StartupFailureLogging(RecordingPackageEventLogger events, string behavior) : IPackageLogging, IPackageEventLogger
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<bool>? BeforeFailureEmission { get; set; }
        public bool? WorkersCancelledBeforeEmission { get; private set; }
        public void Release() => _release.TrySetResult();
        public Microsoft.Extensions.Logging.ILoggerFactory LoggerFactory => NullPackageLogging.Instance.LoggerFactory;
        public IPackageEventLogger Events => this;
        public ValueTask WriteAsync(PackageLogLevel level, string eventName, string message,
            IReadOnlyDictionary<string, object?>? attributes = null, Exception? exception = null, CancellationToken cancellationToken = default)
        {
            if (eventName == "runtime.generation.startup-failed")
                WorkersCancelledBeforeEmission = BeforeFailureEmission?.Invoke();
            var recorded = events.WriteAsync(level, eventName, message, attributes, exception, cancellationToken);
            if (eventName != "runtime.generation.startup-failed") return recorded;
            if (behavior == "block") _release.Task.GetAwaiter().GetResult();
            return behavior switch
            {
                "throw" => ValueTask.FromException(new IOException("Logging must not replace the original startup failure.")),
                "hang" => new(_release.Task),
                _ => recorded,
            };
        }
    }

    [Fact]
    public async Task WorkerGenerationFault_ReportsBeforeBoundedCleanupAndPreservesOriginalWhenCleanupHangs()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = RegressionTestRuntime.Create(scope.Context);
        var lifecycle = new AgentWorkerLifecycle(provider, TimeSpan.FromMilliseconds(50));
        Assert.IsAssignableFrom<ISunderWorkerLifecycleService>(lifecycle);
        lifecycle.CommitGeneration(new PackageRuntimeGeneration(Guid.NewGuid(), 1));
        var reportCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workersWereActiveAtReport = false;
        await lifecycle.ActivateAsync(
            (_, _, _) =>
            {
                workersWereActiveAtReport = provider
                    .GetRequiredService<AgentBackgroundWorkService>()
                    .IsRunning;
                reportCalled.TrySetResult();
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IncludeHistoryWork(provider, releaseCleanup.Task);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var original = new InvalidOperationException("generation ownership failed");

        FaultGenerationCompletion(startup, original);

        await reportCalled.Task.WaitAsync(TestTimeout);
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lifecycle.Completion.WaitAsync(TestTimeout));
        Assert.Same(original, observed);
        Assert.True(workersWereActiveAtReport);

        releaseCleanup.TrySetResult();
        await startup.StopAsync().WaitAsync(TestTimeout);
        await lifecycle.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WorkerGenerationFault_PreservesOriginalWhenCleanupFails()
    {
        using var scope = RegressionTestPackageScope.Create();
        var provider = RegressionTestRuntime.Create(scope.Context);
        var lifecycle = new AgentWorkerLifecycle(provider, TimeSpan.FromSeconds(1));
        lifecycle.CommitGeneration(new PackageRuntimeGeneration(Guid.NewGuid(), 1));
        var reportCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await lifecycle.ActivateAsync(
                (_, _, _) =>
                {
                    reportCalled.TrySetResult();
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None);
            var cleanupFailure = new IOException("cleanup failed");
            IncludeHistoryWork(provider, Task.FromException(cleanupFailure));
            var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
            var original = new InvalidOperationException("generation ownership failed");

            FaultGenerationCompletion(startup, original);

            await reportCalled.Task.WaitAsync(TestTimeout);
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(
                () => lifecycle.Completion.WaitAsync(TestTimeout));
            Assert.Same(original, observed);
            var history = provider.GetRequiredService<HistorySearchIndexingService>();
            Assert.Same(cleanupFailure, await Assert.ThrowsAsync<IOException>(() => history.StopAsync().WaitAsync(TestTimeout)));
            Assert.Same(cleanupFailure, await Assert.ThrowsAsync<IOException>(() => history.StartAsync().WaitAsync(TestTimeout)));
        }
        finally
        {
            try
            {
                await provider.DisposeAsync();
            }
            catch
            {
                // The injected cleanup failure is expected during provider disposal too.
            }
        }
    }

    [Fact]
    public async Task FailedHistoryPreparation_BlocksHistoryButNotDispatchAndCanRetryOnReopen()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new RegressionTestExtensionCatalog();
        catalog.AddProvider(
            RegressionTestBindings.DurableLifecycleObservers,
            new NoOpDurableObserver());
        await using var provider = RegressionTestRuntime.Create(scope.Context, catalog);
        var projection = provider.GetRequiredService<HistorySearchStore>();
        var semanticConfiguration = projection.ChangeConfiguration(
            true,
            "startup-test.embedding",
            "startup-test-provider",
            "startup-test-model",
            new string('a', 64));
        var abandonedGeneration = projection.BeginTextGeneration();
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        using (var connection = OpenDatabase(projection.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER RejectStartupHistoryConfiguration
                BEFORE UPDATE ON HistoryConfiguration
                BEGIN
                    SELECT RAISE(ABORT, 'startup history configuration rejected');
                END;
                """;
            command.ExecuteNonQuery();
        }

        await startup.StartAsync();
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await startup.CommitGenerationAsync(generation);
        Assert.True(provider.GetRequiredService<AgentBackgroundWorkService>().IsRunning);
        var search = provider.GetRequiredService<HistorySearchService>();
        await Assert.ThrowsAsync<SqliteException>(() => search.GetStateAsync(new()));
        await using (var statuses = provider.GetRequiredService<AgentHistoryStatusStream>()
                         .SubscribeAsync(new()).GetAsyncEnumerator())
        {
            await Assert.ThrowsAsync<SqliteException>(() => statuses.MoveNextAsync().AsTask());
        }

        Assert.Equal(semanticConfiguration.Revision, projection.GetConfiguration().Revision);
        Assert.True(projection.GetConfiguration().SemanticEnabled);
        Assert.Equal(1, ExecuteInt64(
            projection.DatabasePath,
            $"SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE GenerationId = {abandonedGeneration};"));

        await startup.StopAsync();
        using (var connection = OpenDatabase(projection.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER RejectStartupHistoryConfiguration;";
            command.ExecuteNonQuery();
        }
        var workspace = provider.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Retry history");
        var sessions = provider.GetRequiredService<AgentSessionService>();
        var session = sessions.CreateSession("Retry session", workspaceId: workspace.WorkspaceId);
        sessions.AppendTextTurn(session.SessionId, AgentMessageRole.User, "startup retry history");
        await startup.StartAsync();
        await startup.CommitGenerationAsync(new PackageRuntimeGeneration(Guid.NewGuid(), 2));
        await search.GetStateAsync(new());
        Assert.False(projection.GetConfiguration().SemanticEnabled);
        Assert.Equal(0, ExecuteInt64(
            projection.DatabasePath,
            $"SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE GenerationId = {abandonedGeneration};"));
        await WaitUntilAsync(() => provider.GetRequiredService<HistorySearchStore>()
            .GetSnapshot().DocumentCount == 1);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(provider.GetRequiredService<AgentBackgroundWorkService>().TryQueue(_ =>
        {
            completed.TrySetResult();
            return Task.CompletedTask;
        }));
        await completed.Task.WaitAsync(TestTimeout);
        await startup.StopAsync();
    }

    [Fact]
    public async Task CanceledStartup_DoesNotLatchStartedState()
    {
        using var scope = RegressionTestPackageScope.Create();
        var catalog = new RegressionTestExtensionCatalog();
        var cleaner = new BlockingSessionDataCleaner();
        var observer = new BlockingLifecycleObserver();
        catalog.AddProvider(RegressionTestBindings.SessionCleaners, cleaner);
        catalog.AddProvider(RegressionTestBindings.DurableLifecycleObservers, observer);
        await using var provider = RegressionTestRuntime.Create(scope.Context, catalog);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var backgroundWork = provider.GetRequiredService<AgentBackgroundWorkService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            startup.StartAsync(cancellation.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            startup.CommitGenerationAsync(generation));
        Assert.Null(store.OwnedRuntimeGeneration);
        Assert.False(backgroundWork.IsRunning);

        await startup.StartAsync();
        Assert.False(backgroundWork.IsRunning);
        var commit = startup.CommitGenerationAsync(generation);
        try
        {
            await commit.WaitAsync(TimeSpan.FromSeconds(2));
            await cleaner.DescriptorReadStarted.WaitAsync(TimeSpan.FromSeconds(2));
            await observer.DescriptorReadStarted.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            cleaner.ReleaseDescriptor();
            observer.ReleaseDescriptor();
            await commit.WaitAsync(TestTimeout);
        }

        Assert.Equal(generation.ActivationId, store.OwnedRuntimeGeneration);
        Assert.True(backgroundWork.IsRunning);
        await startup.StopAsync();
        Assert.Null(store.OwnedRuntimeGeneration);
        Assert.False(backgroundWork.IsRunning);
        var stopped = Assert.IsType<AgentRuntimeGenerationOwnership>(store.GetCurrentRuntimeGeneration());
        Assert.Equal(generation.ActivationId, stopped.Epoch);
        Assert.Equal("Stopped", stopped.Status);
    }

    [Fact]
    public async Task CandidateStart_NewerHostGenerationSupersedesLivePriorGenerationAndRecovers()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = CreateProvider(scope.Context);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var projection = provider.GetRequiredService<HistorySearchStore>();
        var abandonedGeneration = projection.BeginTextGeneration();
        var oldEpoch = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Assert.True(store.TryCommitRuntimeGeneration(
            new PackageRuntimeGeneration(oldEpoch, 1),
            GetCurrentProcessIdentity(),
            expectedCurrentEpoch: null,
            now,
            now.AddMinutes(5)));

        await startup.StartAsync();
        var candidate = new PackageRuntimeGeneration(Guid.NewGuid(), 2);
        await startup.CommitGenerationAsync(candidate).WaitAsync(TestTimeout);

        Assert.Equal(candidate.ActivationId, store.GetCurrentRuntimeGeneration()?.Epoch);
        Assert.Equal(candidate.ActivationId, store.OwnedRuntimeGeneration);
        Assert.Equal("Expired", ExecuteString(
            store.DatabasePath,
            $"SELECT Status FROM AgentRuntimeGenerations WHERE Epoch = '{oldEpoch}';"));
        await provider.GetRequiredService<HistorySearchIndexingService>().WaitForPreparationAsync(CancellationToken.None);
        Assert.Equal(0, ExecuteInt64(
            projection.DatabasePath,
            $"SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE GenerationId = {abandonedGeneration};"));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(provider.GetRequiredService<AgentBackgroundWorkService>().TryQueue(_ =>
        {
            completed.TrySetResult();
            return Task.CompletedTask;
        }));
        await completed.Task.WaitAsync(TestTimeout);
        await startup.StopAsync();
    }

    [Fact]
    public async Task CandidateFailureBeforeCommit_LeavesPriorGenerationAndWorkUntouched()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = CreateProvider(scope.Context);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var projection = provider.GetRequiredService<HistorySearchStore>();
        var abandonedGeneration = projection.BeginTextGeneration();
        var oldEpoch = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Assert.True(store.TryCommitRuntimeGeneration(
            new PackageRuntimeGeneration(oldEpoch, 1),
            GetCurrentProcessIdentity(),
            expectedCurrentEpoch: null,
            now,
            now.AddMinutes(5)));

        await startup.StartAsync();
        await startup.StopAsync();

        var current = Assert.IsType<AgentRuntimeGenerationOwnership>(store.GetCurrentRuntimeGeneration());
        Assert.Null(store.OwnedRuntimeGeneration);
        Assert.Equal(oldEpoch, current.Epoch);
        Assert.Equal("Committed", current.Status);
        Assert.Equal(1, ExecuteInt64(
            projection.DatabasePath,
            $"SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE GenerationId = {abandonedGeneration};"));
    }

    [Fact]
    public async Task FirstCommittedStartup_RecoversGenerationOwnedByDeadProcess()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = CreateProvider(scope.Context);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var projection = provider.GetRequiredService<HistorySearchStore>();
        var abandonedGeneration = projection.BeginTextGeneration();
        var deadEpoch = Guid.NewGuid();
        var currentProcess = GetCurrentProcessIdentity();
        var now = DateTimeOffset.UtcNow;
        Assert.True(store.TryCommitRuntimeGeneration(
            new PackageRuntimeGeneration(deadEpoch, 1),
            currentProcess with { StartedAtUtc = currentProcess.StartedAtUtc.AddDays(-1) },
            expectedCurrentEpoch: null,
            now,
            now.AddMinutes(5)));
        var candidate = new PackageRuntimeGeneration(Guid.NewGuid(), 1);

        await startup.StartAsync();
        await startup.CommitGenerationAsync(candidate).WaitAsync(TestTimeout);

        Assert.Equal(candidate.ActivationId, store.GetCurrentRuntimeGeneration()?.Epoch);
        await provider.GetRequiredService<HistorySearchIndexingService>().WaitForPreparationAsync(CancellationToken.None);
        Assert.Equal(0, ExecuteInt64(
            projection.DatabasePath,
            $"SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE GenerationId = {abandonedGeneration};"));
        Assert.Equal("Dead", ExecuteString(
            store.DatabasePath,
            $"SELECT Status FROM AgentRuntimeGenerations WHERE Epoch = '{deadEpoch}';"));
        await startup.StopAsync();
    }

    [Fact]
    public async Task CommittedStartup_TakesOverExpiredPriorEpoch()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = CreateProvider(scope.Context);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var expiredEpoch = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Assert.True(store.TryCommitRuntimeGeneration(
            new PackageRuntimeGeneration(expiredEpoch, 1),
            GetCurrentProcessIdentity(),
            expectedCurrentEpoch: null,
            now,
            now.AddSeconds(-1)));
        var candidate = new PackageRuntimeGeneration(Guid.NewGuid(), 2);

        await startup.StartAsync();
        await startup.CommitGenerationAsync(candidate).WaitAsync(TestTimeout);

        Assert.Equal(candidate.ActivationId, store.GetCurrentRuntimeGeneration()?.Epoch);
        Assert.Equal("Expired", ExecuteString(
            store.DatabasePath,
            $"SELECT Status FROM AgentRuntimeGenerations WHERE Epoch = '{expiredEpoch}';"));
        await startup.StopAsync();
    }

    [Fact]
    public async Task HostTimeout_KeepsLeaseUntilOwnedWorkDrainsAndBlocksPeerGeneration()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = CreateProvider(scope.Context);
        await using var replacementProvider = CreateProvider(scope.Context);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var background = provider.GetRequiredService<AgentBackgroundWorkService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await startup.StartAsync();
        await startup.CommitGenerationAsync(generation);
        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = background.RunOwnedAsync(async cancellationToken =>
        {
            using var registration = cancellationToken.Register(cancellationObserved.SetResult);
            workStarted.SetResult();
            await releaseWork.Task.ConfigureAwait(false);
            return true;
        });
        await workStarted.Task.WaitAsync(TestTimeout);

        using var callerCancellation = new CancellationTokenSource();
        var stop = startup.StopAsync(callerCancellation.Token);
        await cancellationObserved.Task.WaitAsync(TestTimeout);
        var hostWait = stop.WaitAsync(callerCancellation.Token);
        callerCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hostWait);

        Assert.False(stop.IsCompleted);
        Assert.Equal(generation.ActivationId, store.OwnedRuntimeGeneration);
        Assert.Equal("Committed", store.GetCurrentRuntimeGeneration()?.Status);
        var replacement = replacementProvider.GetRequiredService<AgentRuntimeStartupService>();
        var replacementGeneration = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await replacement.StartAsync();
        var replacementCommit = replacement.CommitGenerationAsync(replacementGeneration);
        Assert.False(replacementCommit.IsCompleted);
        Assert.Equal(generation.ActivationId, store.GetCurrentRuntimeGeneration()?.Epoch);

        releaseWork.SetResult();
        await stop.WaitAsync(TestTimeout);
        Assert.True(await work);
        await replacementCommit.WaitAsync(TestTimeout);

        Assert.Equal(replacementGeneration.ActivationId, store.GetCurrentRuntimeGeneration()?.Epoch);
        Assert.Equal(replacementGeneration.ActivationId,
            replacementProvider.GetRequiredService<AgentLocalStore>().OwnedRuntimeGeneration);
        await replacement.StopAsync();
    }

    [Fact]
    public async Task HeartbeatSqliteFailures_RetryUntilSafetyDeadlineThenFaultAndDrain()
    {
        using var scope = RegressionTestPackageScope.Create();
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var delays = new ManualDelayQueue();
        var options = CreateFastLeaseOptions(clock, delays);
        await using var provider = CreateProvider(scope.Context, options);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var background = provider.GetRequiredService<AgentBackgroundWorkService>();
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await startup.StartAsync();
        await startup.CommitGenerationAsync(generation);
        using (var connection = OpenDatabase(store.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $$"""
                CREATE TRIGGER RejectGenerationHeartbeat
                BEFORE UPDATE OF LastHeartbeatAtUtc ON AgentRuntimeGenerations
                WHEN OLD.Epoch = '{{generation.ActivationId}}'
                BEGIN
                    SELECT RAISE(ABORT, 'heartbeat storage unavailable');
                END;
                """;
            command.ExecuteNonQuery();
        }

        var completion = startup.GenerationCompletion;
        var delayCount = 0;
        while (!completion.IsCompleted)
        {
            var nextDelay = delays.NextAsync();
            var winner = await Task.WhenAny(nextDelay, completion).WaitAsync(TestTimeout);
            if (ReferenceEquals(winner, completion))
            {
                break;
            }

            var pending = await nextDelay;
            delayCount++;
            Assert.True(delayCount < 10, "Heartbeat retry exceeded its bounded lease-safe window.");
            clock.Advance(pending.Delay);
            pending.Release();
        }

        await Assert.ThrowsAsync<AgentRuntimeGenerationHeartbeatException>(async () => await completion);
        Assert.True(delayCount >= 3);
        await startup.StopAsync().WaitAsync(TestTimeout);
        Assert.False(background.IsRunning);
        Assert.Null(store.OwnedRuntimeGeneration);
        Assert.Equal("Stopped", store.GetCurrentRuntimeGeneration()?.Status);
    }

    [Fact]
    public async Task HeartbeatTransientSqliteFailure_RetriesAndRenewsBeforeDeadline()
    {
        using var scope = RegressionTestPackageScope.Create();
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var delays = new ManualDelayQueue();
        await using var provider = CreateProvider(
            scope.Context,
            CreateFastLeaseOptions(clock, delays));
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await startup.StartAsync();
        await startup.CommitGenerationAsync(generation);
        var initialExpiration = Assert.IsType<AgentRuntimeGenerationOwnership>(
            store.GetCurrentRuntimeGeneration()).LeaseExpiresAtUtc;
        using (var connection = OpenDatabase(store.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $$"""
                CREATE TRIGGER RejectGenerationHeartbeat
                BEFORE UPDATE OF LastHeartbeatAtUtc ON AgentRuntimeGenerations
                WHEN OLD.Epoch = '{{generation.ActivationId}}'
                BEGIN
                    SELECT RAISE(ABORT, 'transient heartbeat storage failure');
                END;
                """;
            command.ExecuteNonQuery();
        }

        var heartbeat = await delays.NextAsync().WaitAsync(TestTimeout);
        clock.Advance(heartbeat.Delay);
        heartbeat.Release();
        var retry = await delays.NextAsync().WaitAsync(TestTimeout);
        using (var connection = OpenDatabase(store.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER RejectGenerationHeartbeat;";
            command.ExecuteNonQuery();
        }
        clock.Advance(retry.Delay);
        retry.Release();
        _ = await delays.NextAsync().WaitAsync(TestTimeout);

        Assert.False(startup.GenerationCompletion.IsCompleted);
        Assert.True(store.GetCurrentRuntimeGeneration()?.LeaseExpiresAtUtc > initialExpiration);
        await startup.StopAsync().WaitAsync(TestTimeout);
        Assert.Equal("Stopped", store.GetCurrentRuntimeGeneration()?.Status);
    }

    [Fact]
    public async Task HeartbeatWriteLock_FencesAllWorkersBeforeExpiryAndRejectsLateRenewal()
    {
        using var scope = RegressionTestPackageScope.Create();
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var heartbeatDelays = new ManualDelayQueue();
        var deadlineDelays = new ManualDelayQueue();
        var replacementDelays = new ManualDelayQueue();
        var renewalCommandStarting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = CreateProvider(
            scope.Context,
            CreateWriteLockLeaseOptions(
                clock,
                heartbeatDelays,
                deadlineDelays,
                () => renewalCommandStarting.TrySetResult()));
        await using var replacementProvider = CreateProvider(
            scope.Context,
            CreateWriteLockLeaseOptions(clock, replacementDelays));
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await startup.StartAsync();
        await startup.CommitGenerationAsync(generation);
        var replacement = replacementProvider.GetRequiredService<AgentRuntimeStartupService>();
        var replacementGeneration = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await replacement.StartAsync();
        var initialOwnership = Assert.IsType<AgentRuntimeGenerationOwnership>(
            store.GetCurrentRuntimeGeneration());
        var initialHeartbeat = ExecuteString(
            store.DatabasePath,
            $"SELECT LastHeartbeatAtUtc FROM AgentRuntimeGenerations WHERE Epoch = '{generation.ActivationId}';");
        var workerLifetimes = CaptureWorkerLifetimes(provider);
        PendingDelay replacementPoll;

        using (var lockConnection = OpenDatabase(store.DatabasePath))
        using (var writeLock = lockConnection.BeginTransaction(deferred: false))
        {
            var heartbeat = await heartbeatDelays.NextAsync().WaitAsync(TestTimeout);
            clock.Advance(heartbeat.Delay);
            heartbeat.Release();
            await renewalCommandStarting.Task.WaitAsync(TestTimeout);

            var safetyDeadline = await deadlineDelays.NextAsync().WaitAsync(TestTimeout);
            clock.Advance(safetyDeadline.Delay);
            safetyDeadline.Release();

            await Assert.ThrowsAsync<AgentRuntimeGenerationHeartbeatException>(
                async () => await startup.GenerationCompletion);
            try
            {
                await WaitUntilAsync(() => workerLifetimes.All(lifetime => lifetime.IsCancellationRequested));
            }
            catch (TimeoutException)
            {
                var workerNames = new[] { "History", "Run", "Lifecycle", "Cleanup", "Background" };
                Assert.Fail($"Workers were not cancellation-fenced: {string.Join(", ", workerLifetimes
                    .Select((lifetime, index) => (lifetime, index))
                    .Where(item => !item.lifetime.IsCancellationRequested)
                    .Select(item => workerNames[item.index]))}");
            }
            Assert.True(store.IsRuntimeGenerationFenced(generation.ActivationId));
            Assert.True(clock.GetUtcNow() < initialOwnership.LeaseExpiresAtUtc);

            var replacementCommit = replacement.CommitGenerationAsync(replacementGeneration);
            replacementPoll = await replacementDelays.NextAsync().WaitAsync(TestTimeout);
            Assert.False(replacementCommit.IsCompleted);
            Assert.Equal(generation.ActivationId, store.GetCurrentRuntimeGeneration()?.Epoch);

            writeLock.Rollback();
            var untilExpiry = initialOwnership.LeaseExpiresAtUtc - clock.GetUtcNow();
            clock.Advance(untilExpiry + TimeSpan.FromMilliseconds(1));
            replacementPoll.Release();
            await replacementCommit.WaitAsync(TestTimeout);
            await startup.StopAsync().WaitAsync(TestTimeout);

            Assert.Equal(replacementGeneration.ActivationId, store.GetCurrentRuntimeGeneration()?.Epoch);
            Assert.Equal(initialHeartbeat, ExecuteString(
                store.DatabasePath,
                $"SELECT LastHeartbeatAtUtc FROM AgentRuntimeGenerations WHERE Epoch = '{generation.ActivationId}';"));
            Assert.Contains(
                ExecuteString(
                    store.DatabasePath,
                    $"SELECT Status FROM AgentRuntimeGenerations WHERE Epoch = '{generation.ActivationId}';"),
                new[] { "Expired", "Stopped" });
            await replacement.StopAsync();
        }
    }

    [Fact]
    public async Task Shutdown_FansOutWorkerCancellationBeforeBlockedHistoryDrain()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var provider = CreateProvider(scope.Context);
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await startup.StartAsync();
        await startup.CommitGenerationAsync(generation);
        var workerLifetimes = CaptureWorkerLifetimes(provider);
        var releaseHistoryDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IncludeHistoryWork(provider, releaseHistoryDrain.Task);

        var stop = startup.StopAsync();

        await WaitUntilAsync(() => workerLifetimes.All(lifetime => lifetime.IsCancellationRequested));
        Assert.False(stop.IsCompleted);
        Assert.Equal(generation.ActivationId,
            provider.GetRequiredService<AgentLocalStore>().OwnedRuntimeGeneration);

        releaseHistoryDrain.SetResult();
        await stop.WaitAsync(TestTimeout);
        Assert.Null(provider.GetRequiredService<AgentLocalStore>().OwnedRuntimeGeneration);
    }

    [Fact]
    public async Task StolenEpoch_FencesAdmissionFaultsCompletionAndPreservesReplacementOwner()
    {
        using var scope = RegressionTestPackageScope.Create();
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var delays = new ManualDelayQueue();
        await using var provider = CreateProvider(scope.Context, CreateFastLeaseOptions(clock, delays));
        var startup = provider.GetRequiredService<AgentRuntimeStartupService>();
        var store = provider.GetRequiredService<AgentLocalStore>();
        var sessions = provider.GetRequiredService<AgentSessionService>();
        var workspace = provider.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Epoch fence");
        var session = sessions.CreateSession("Epoch fence", workspaceId: workspace.WorkspaceId);
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);
        await startup.StartAsync();
        await startup.CommitGenerationAsync(generation);
        store.EnsureRuntimeGenerationCurrent();
        var replacementEpoch = Guid.NewGuid();
        StealGeneration(store.DatabasePath, generation.ActivationId, replacementEpoch, clock.GetUtcNow());
        Assert.Throws<AgentRuntimeGenerationOwnershipLostException>(store.EnsureRuntimeGenerationCurrent);
        Assert.Throws<AgentRuntimeGenerationOwnershipLostException>(() => store.HasDueSessionCleanupJobs(DateTimeOffset.UtcNow));
        var userTurnId = Guid.NewGuid();
        var fingerprint = AgentUserTurnRequestFingerprint.Compute(
            session.SessionId,
            "profile.test",
            workspace.WorkspaceId,
            "must be fenced",
            AgentRunAdmissionKind.Normal,
            rollbackAnchorTurnId: null,
            []);
        var request = new AgentUserTurnAdmissionRequest(
            userTurnId,
            session.SessionId,
            "profile.test",
            workspace.WorkspaceId,
            "must be fenced",
            AgentRunAdmissionKind.Normal,
            RollbackAnchorTurnId: null,
            fingerprint,
            []);

        Assert.Throws<AgentRuntimeGenerationOwnershipLostException>(() => store.AdmitUserTurn(request));
        Assert.Null(store.GetRunByUserTurnId(userTurnId));

        var heartbeat = await delays.NextAsync().WaitAsync(TestTimeout);
        clock.Advance(heartbeat.Delay);
        heartbeat.Release();
        await Assert.ThrowsAsync<AgentRuntimeGenerationOwnershipLostException>(
            async () => await startup.GenerationCompletion);
        await startup.StopAsync().WaitAsync(TestTimeout);

        var current = Assert.IsType<AgentRuntimeGenerationOwnership>(store.GetCurrentRuntimeGeneration());
        Assert.Equal(replacementEpoch, current.Epoch);
        Assert.Equal("Committed", current.Status);
        Assert.Null(store.OwnedRuntimeGeneration);
        Assert.Equal("Expired", ExecuteString(
            store.DatabasePath,
            $"SELECT Status FROM AgentRuntimeGenerations WHERE Epoch = '{generation.ActivationId}';"));
    }

    [Fact]
    public async Task StolenEpoch_FencesPausedHistoryActivationAndPreservesReplacementProjectionOwner()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var originalProvider = CreateProvider(scope.Context);
        var originalStartup = originalProvider.GetRequiredService<AgentRuntimeStartupService>();
        var originalStore = originalProvider.GetRequiredService<AgentLocalStore>();
        var originalProjection = originalProvider.GetRequiredService<HistorySearchStore>();
        var originalIndexer = originalProvider.GetRequiredService<HistorySearchIndexingService>();
        var originalEpoch = Guid.NewGuid();
        await originalStartup.StartAsync();
        await originalStartup.CommitGenerationAsync(new PackageRuntimeGeneration(originalEpoch, 1));
        var workspace = originalProvider.GetRequiredService<AgentWorkspaceService>()
            .CreateWorkspace("History epoch fence");
        var sessions = originalProvider.GetRequiredService<AgentSessionService>();
        var session = sessions.CreateSession("History epoch fence", workspaceId: workspace.WorkspaceId);
        sessions.AppendTextTurn(session.SessionId, AgentMessageRole.User, "owned history baseline");
        await WaitUntilAsync(() => originalProjection.GetSnapshot().DocumentCount == 1);
        var activeBeforeTakeover = originalProjection.GetSnapshot().ActiveTextGenerationId;
        await using var replacementProvider = CreateProvider(scope.Context);
        var replacementStartup = replacementProvider.GetRequiredService<AgentRuntimeStartupService>();
        var activationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseActivation = new ManualResetEventSlim();
        originalProjection.BeforeMutation = mutation =>
        {
            if (mutation == "activate-text-generation")
            {
                activationEntered.TrySetResult();
                Assert.True(releaseActivation.Wait(TimeSpan.FromSeconds(10)));
            }
        };
        originalIndexer.RequestRebuild();
        await activationEntered.Task.WaitAsync(TestTimeout);
        var staleStagingGeneration = ExecuteInt64(
            originalProjection.DatabasePath,
            "SELECT GenerationId FROM HistoryProjectionGenerations WHERE State = 'Staging' ORDER BY GenerationId DESC LIMIT 1;");
        var replacementEpoch = Guid.NewGuid();
        StealGeneration(originalStore.DatabasePath, originalEpoch, replacementEpoch, DateTimeOffset.UtcNow);

        await replacementStartup.StartAsync();
        var replacementIndexer = replacementProvider.GetRequiredService<HistorySearchIndexingService>();
        Task preparation;
        try
        {
            await replacementStartup.CommitGenerationAsync(new PackageRuntimeGeneration(replacementEpoch, 2))
                .WaitAsync(TestTimeout);
            preparation = replacementIndexer.WaitForPreparationAsync(CancellationToken.None);
            Assert.False(preparation.IsCompleted);
        }
        finally
        {
            originalProjection.BeforeMutation = null;
            releaseActivation.Set();
        }
        await preparation.WaitAsync(TestTimeout);
        var replacementProjection = replacementProvider.GetRequiredService<HistorySearchStore>();
        var replacementState = replacementProvider.GetRequiredService<HistorySearchRuntimeState>();
        await WaitUntilAsync(() => replacementProjection.GetSnapshot().ActiveTextGenerationId is not null
                                   || replacementState.Current.FailureCode is not null);
        Assert.True(
            replacementProjection.GetSnapshot().ActiveTextGenerationId is not null,
            $"Replacement History startup failed: {replacementState.Current.FailureCode} {replacementState.Current.FailureMessage}");

        Assert.Equal(replacementEpoch, replacementProjection.GetSnapshot().RuntimeEpoch);
        Assert.Equal(replacementEpoch, replacementIndexer.RuntimeEpoch);
        Assert.Equal(
            replacementEpoch,
            Assert.IsType<HistoryProjectionGeneration>(replacementProjection.GetActiveTextGeneration()).RuntimeEpoch);
        Assert.Equal(activeBeforeTakeover, replacementProjection.GetSnapshot().ActiveTextGenerationId);
        Assert.Equal(0, ExecuteInt64(
            replacementProjection.DatabasePath,
            $"SELECT COUNT(*) FROM HistoryProjectionGenerations WHERE GenerationId = {staleStagingGeneration};"));

        await replacementStartup.StopAsync();
        await originalStartup.StopAsync();
    }

    private static long ExecuteInt64(string databasePath, string sql)
    {
        using var connection = OpenDatabase(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string ExecuteString(string databasePath, string sql)
    {
        using var connection = OpenDatabase(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar())!;
    }

    private static RegressionTestRuntime CreateProvider(
        IPackageContext context,
        AgentRuntimeGenerationOptions? generationOptions = null)
    {
        var runtime = RegressionTestRuntime.Create(context);
        if (generationOptions is not null)
        {
            // Configure the generated graph's options before its lazy startup
            // service is constructed; retain the fixture's controlled lease clock.
            var configured = runtime.GetRequiredService<AgentRuntimeGenerationOptions>();
            foreach (var property in typeof(AgentRuntimeGenerationOptions).GetProperties(
                         BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(property => property.SetMethod is not null))
                property.SetValue(configured, property.GetValue(generationOptions));
        }
        return runtime;
    }

    private static AgentRuntimeGenerationOptions CreateFastLeaseOptions(
        TimeProvider timeProvider,
        ManualDelayQueue delays,
        Action? renewalCommandStarting = null)
    {
        var deadlineDelays = new ManualDelayQueue();
        return new AgentRuntimeGenerationOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(10),
            HeartbeatInterval = TimeSpan.FromSeconds(2),
            ClaimPollInterval = TimeSpan.FromMilliseconds(10),
            RetryInitialDelay = TimeSpan.FromSeconds(1),
            RetryMaximumDelay = TimeSpan.FromSeconds(2),
            LeaseSafetyMargin = TimeSpan.FromSeconds(2),
            TimeProvider = timeProvider,
            DelayAsync = delays.DelayAsync,
            DeadlineDelayAsync = deadlineDelays.DelayAsync,
            RenewalCommandStarting = renewalCommandStarting,
        };
    }

    private static AgentRuntimeGenerationOptions CreateWriteLockLeaseOptions(
        TimeProvider timeProvider,
        ManualDelayQueue delays,
        ManualDelayQueue? deadlineDelays = null,
        Action? renewalCommandStarting = null)
    {
        deadlineDelays ??= new ManualDelayQueue();
        return new AgentRuntimeGenerationOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(20),
            HeartbeatInterval = TimeSpan.FromSeconds(2),
            ClaimPollInterval = TimeSpan.FromMilliseconds(10),
            RetryInitialDelay = TimeSpan.FromSeconds(1),
            RetryMaximumDelay = TimeSpan.FromSeconds(2),
            LeaseSafetyMargin = TimeSpan.FromSeconds(5),
            RenewalCommandTimeout = TimeSpan.FromSeconds(4),
            TimeProvider = timeProvider,
            DelayAsync = delays.DelayAsync,
            DeadlineDelayAsync = deadlineDelays.DelayAsync,
            RenewalCommandStarting = renewalCommandStarting,
        };
    }

    private static void StealGeneration(
        string databasePath,
        Guid previousEpoch,
        Guid replacementEpoch,
        DateTimeOffset now)
    {
        using var connection = OpenDatabase(databasePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var expire = connection.CreateCommand())
        {
            expire.Transaction = transaction;
            expire.CommandText = "UPDATE AgentRuntimeGenerations SET Status = 'Expired', StoppedAtUtc = $now WHERE Epoch = $epoch;";
            expire.Parameters.AddWithValue("$now", now.ToString("O"));
            expire.Parameters.AddWithValue("$epoch", previousEpoch.ToString());
            Assert.Equal(1, expire.ExecuteNonQuery());
        }
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO AgentRuntimeGenerations (
                    Epoch, RuntimeSessionGeneration, ProcessId, ProcessStartedAtUtc,
                    Status, CreatedAtUtc, CommittedAtUtc, LastHeartbeatAtUtc,
                    LeaseExpiresAtUtc, StoppedAtUtc)
                VALUES ($epoch, 2, 1, $now, 'Committed', $now, $now, $now, $expires, NULL);
                """;
            insert.Parameters.AddWithValue("$epoch", replacementEpoch.ToString());
            insert.Parameters.AddWithValue("$now", now.ToString("O"));
            insert.Parameters.AddWithValue("$expires", now.AddMinutes(1).ToString("O"));
            insert.ExecuteNonQuery();
        }
        using (var publish = connection.CreateCommand())
        {
            publish.Transaction = transaction;
            publish.CommandText = "UPDATE AgentRuntimeGenerationState SET CurrentEpoch = $epoch WHERE SingletonId = 1;";
            publish.Parameters.AddWithValue("$epoch", replacementEpoch.ToString());
            Assert.Equal(1, publish.ExecuteNonQuery());
        }
        transaction.Commit();
    }

    private static AgentRuntimeProcessIdentity GetCurrentProcessIdentity()
    {
        using var process = Process.GetCurrentProcess();
        return new AgentRuntimeProcessIdentity(
            process.Id,
            new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TestTimeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for startup retry state.");
            }
            await Task.Delay(20);
        }
    }

    private static AgentRuntimeWorkerCancellation[] CaptureWorkerLifetimes(IServiceProvider provider)
        =>
        [
            GetPrivateField<AgentRuntimeWorkerCancellation>(
                provider.GetRequiredService<HistorySearchIndexingService>(),
                "_lifetime"),
            GetPrivateField<AgentRuntimeWorkerCancellation>(
                provider.GetRequiredService<AgentRunDispatcher>(),
                "_lifetime"),
            GetPrivateField<AgentRuntimeWorkerCancellation>(
                provider.GetRequiredService<AgentLifecycleDispatcher>(),
                "_lifetime"),
            GetPrivateField<AgentRuntimeWorkerCancellation>(
                provider.GetRequiredService<AgentSessionCleanupDispatcher>(),
                "_lifetime"),
            GetPrivateField<AgentRuntimeWorkerCancellation>(
                provider.GetRequiredService<AgentBackgroundWorkService>(),
                "_lifetime"),
        ];

    private static T GetPrivateField<T>(object instance, string name)
        => (T)(instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance)
               ?? throw new InvalidOperationException($"Field '{name}' was not found on '{instance.GetType().Name}'."));

    private static void IncludeHistoryWork(IServiceProvider provider, Task cleanup)
    {
        var history = provider.GetRequiredService<HistorySearchIndexingService>();
        var worker = GetPrivateField<Task>(history, "_worker");
        typeof(HistorySearchIndexingService).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(history, Task.WhenAll(worker, cleanup));
    }

    private static void FaultGenerationCompletion(
        AgentRuntimeStartupService startup,
        Exception exception)
    {
        var completion = GetPrivateField<TaskCompletionSource>(startup, "_generationCompletion");
        Assert.True(completion.TrySetException(exception));
    }

    private sealed class NoOpDurableObserver : IAgentDurableLifecycleObserver
    {
        public string ObserverId => "test.startup-observer";

        public string DisplayName => "Startup observer";

        public ValueTask HandleDurableLifecycleEventAsync(
            AgentDurableLifecycleEventEnvelope lifecycleEvent,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class BlockingActivationRpcClient : ISunderRpcClient
    {
        public ValueTask<SunderRpcProviderSnapshot?> GetProviderAsync(
            SunderRpcEndpointReference endpoint,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<SunderRpcProviderSnapshot?>(null);

        public ValueTask<bool> TryReportInvariantViolationAsync(
            SunderRpcEndpointReference endpoint,
            Exception exception,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);

        public async ValueTask<SunderRpcCatalogSnapshot> DiscoverAsync(
            string contractId,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }

        public async IAsyncEnumerable<SunderRpcCatalogEvent> WatchAsync(
            long afterRevision,
            long afterSequence,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }

        public ValueTask<JsonElement> InvokeAsync(
            SunderRpcEndpointReference endpoint,
            string serviceId,
            string methodId,
            JsonElement request,
            SunderRpcCallOptions? options = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<JsonElement>(new NotSupportedException());

        public async IAsyncEnumerable<JsonElement> SubscribeAsync(
            SunderRpcEndpointReference endpoint,
            string serviceId,
            string methodId,
            JsonElement request,
            SunderRpcCallOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class BlockingSessionDataCleaner : IAgentSessionDataCleaner
    {
        private readonly TaskCompletionSource _descriptorReadStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseDescriptor = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string CleanerId
        {
            get
            {
                _descriptorReadStarted.TrySetResult();
                _releaseDescriptor.Task.GetAwaiter().GetResult();
                return "test.blocking-cleaner";
            }
        }

        internal Task DescriptorReadStarted => _descriptorReadStarted.Task;

        public void DeleteSessionData(Guid sessionId)
        {
        }

        internal void ReleaseDescriptor() => _releaseDescriptor.TrySetResult();
    }

    private sealed class BlockingLifecycleObserver : IAgentDurableLifecycleObserver
    {
        private readonly TaskCompletionSource _descriptorReadStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseDescriptor = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string ObserverId
        {
            get
            {
                _descriptorReadStarted.TrySetResult();
                _releaseDescriptor.Task.GetAwaiter().GetResult();
                return "test.blocking-observer";
            }
        }

        public string DisplayName => "Blocking startup observer";

        internal Task DescriptorReadStarted => _descriptorReadStarted.Task;

        public ValueTask HandleDurableLifecycleEventAsync(
            AgentDurableLifecycleEventEnvelope lifecycleEvent,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        internal void ReleaseDescriptor() => _releaseDescriptor.TrySetResult();
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private long _utcTicks = now.UtcTicks;

        public override DateTimeOffset GetUtcNow()
            => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _utcTicks);

        internal void Advance(TimeSpan duration)
            => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }

    private sealed class ManualDelayQueue
    {
        private readonly Channel<PendingDelay> _delays = Channel.CreateUnbounded<PendingDelay>();

        internal Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            var pending = new PendingDelay(delay, cancellationToken);
            if (!_delays.Writer.TryWrite(pending))
            {
                throw new InvalidOperationException("Manual delay queue rejected a delay.");
            }
            return pending.Completion;
        }

        internal async Task<PendingDelay> NextAsync()
        {
            while (true)
            {
                var pending = await _delays.Reader.ReadAsync();
                if (!pending.Completion.IsCanceled)
                {
                    return pending;
                }
            }
        }
    }

    private sealed class PendingDelay
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;

        internal PendingDelay(TimeSpan delay, CancellationToken cancellationToken)
        {
            Delay = delay;
            _registration = cancellationToken.Register(() => _completion.TrySetCanceled(cancellationToken));
            _ = DisposeRegistrationAsync();
        }

        internal TimeSpan Delay { get; }

        internal Task Completion => _completion.Task;

        internal void Release() => _completion.TrySetResult();

        private async Task DisposeRegistrationAsync()
        {
            try
            {
                await _completion.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _registration.Dispose();
            }
        }
    }
}
