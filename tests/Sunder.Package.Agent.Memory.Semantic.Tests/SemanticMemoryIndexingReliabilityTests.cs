extern alias MemoryWorker;

using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic.Runtime;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic.Services;
using PackageRuntimeGeneration = MemoryWorker::Sunder.Package.Agent.Contracts.PackageRuntimeGeneration;
using AgentEmbeddingGenerationResult = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentEmbeddingGenerationResult;
using AgentEmbeddingModelDescriptor = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentEmbeddingModelDescriptor;
using AgentEmbeddingProviderDescriptor = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentEmbeddingProviderDescriptor;
using AgentEmbeddingProviderReadiness = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentEmbeddingProviderReadiness;
using AgentProfileModelBindingRecord = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentProfileModelBindingRecord;
using AgentProfileRecord = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentProfileRecord;
using AgentSessionRecord = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentSessionRecord;
using AgentSessionState = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentSessionState;
using AgentTurnRecord = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentTurnRecord;
using AgentSessionContextCheckpointRecord = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentSessionContextCheckpointRecord;
using AgentRunCheckpointRecord = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentRunCheckpointRecord;
using AgentWorkspaceRecord = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models.AgentWorkspaceRecord;
using IEmbeddingProviderService = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Embedding_Provider.IEmbeddingProviderService;
using IRuntimeCatalogService = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Runtime_Catalog.IRuntimeCatalogService;
using MemoryModels = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class SemanticMemoryIndexingReliabilityTests
{
    private static Sunder.Sdk.Rpc.SunderRpcOffsetDateTime RpcTimestamp(DateTimeOffset value)
        => new(value.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public async Task Inspector_CombinesInitialResetsAndKeepsObservingSessionsAcrossRunActivity()
    {
        await using var harness = new IndexingHarness();
        await using var resolver = harness.CreateResolver();
        using var inspector = new MemoryInspectorService(
            harness.Store, harness.Backend, harness.Worker, resolver, new SemanticMemoryMetricsService());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var changes = inspector.ChangesAsync(stop.Token).GetAsyncEnumerator();
        var first = changes.MoveNextAsync().AsTask();
        var catalog = harness.RuntimeCatalog;
        Assert.False(first.IsCompleted);
        await catalog.Watching.Task.WaitAsync(stop.Token);
        var events = catalog.Events.Writer;
        await events.WriteAsync(new MemoryModels.AgentRuntimeCatalogResetEvent { Sequence = 1 }, stop.Token);
        Assert.True(await first);
        Assert.Equal(MemoryChangeKind.ResetRequired, changes.Current.Kind);

        var id = harness.Session.SessionId;
        await events.WriteAsync(new MemoryModels.AgentRunActivityCatalogEvent
        {
            Sequence = 2, SessionId = id,
            Activity = new()
            {
                Sequence = 1, RunRevision = 1, Kind = MemoryModels.AgentRunActivityKind.Thinking,
                Text = "Thinking", CreatedAtUtc = RpcTimestamp(DateTimeOffset.UtcNow),
            },
        }, stop.Token);
        await events.WriteAsync(new MemoryModels.AgentSessionCatalogEvent { Sequence = 3, SessionId = id }, stop.Token);
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(new MemoryChanged(MemoryChangeKind.Session, id), changes.Current);

        await events.WriteAsync(new MemoryModels.AgentSessionCatalogEvent { Sequence = 5, SessionId = id }, stop.Token);
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(MemoryChangeKind.ResetRequired, changes.Current.Kind);
    }

    [Fact]
    public async Task Inspector_StalledCatalogAllowsReadsAndDeliversLateResetAfterAnotherReaderCancels()
    {
        await using var harness = new IndexingHarness();
        await using var resolver = harness.CreateResolver();
        using var inspector = new MemoryInspectorService(
            harness.Store, harness.Backend, harness.Worker, resolver, new SemanticMemoryMetricsService());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        await using var leaving = inspector.ChangesAsync(cancel.Token).GetAsyncEnumerator();
        var waiting = leaving.MoveNextAsync().AsTask();
        await using var remaining = inspector.ChangesAsync(stop.Token).GetAsyncEnumerator();
        var initial = remaining.MoveNextAsync().AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(await initial);
        Assert.Equal(MemoryChangeKind.ResetRequired, remaining.Current.Kind);
        await harness.RuntimeCatalog.Events.Writer.WriteAsync(
            new MemoryModels.AgentRuntimeCatalogResetEvent { Sequence = 1 }, stop.Token);
        Assert.True(await remaining.MoveNextAsync());
        Assert.Equal(MemoryChangeKind.ResetRequired, remaining.Current.Kind);
    }

    [Fact]
    public async Task Reindex_FailureAndCancellation_PreservePreviousCompleteGeneration()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("First durable memory.");
        harness.AddMemory("Second durable memory.");
        harness.Provider.VectorVersion = 1;
        await harness.ReindexAsync();
        var original = Snapshot(harness);

        harness.Provider.VectorVersion = 2;
        harness.Provider.Mode = EmbeddingProviderMode.Fail;
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.ReindexAsync());
        Assert.Equal(original, Snapshot(harness));

        harness.Provider.Mode = EmbeddingProviderMode.WaitForCancellation;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.ReindexAsync(cancellation.Token));
        Assert.Equal(original, Snapshot(harness));
    }

    [Fact]
    public async Task BackgroundService_StartStopStart_ProcessesNewGenerationAfterRestart()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("First durable memory.");

        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1);
        await harness.Worker.StopAsync();

        harness.AddMemory("Second durable memory.");
        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 2);
        await harness.Worker.StopAsync();

        Assert.False(harness.Worker.GetStatus().IsRunning);
        Assert.Equal(2, harness.ActiveEmbeddings.Count);
    }

    [Fact]
    public async Task BackgroundService_CandidateStartIsPreparationOnlyAndDiscardIsNonDestructive()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("A discarded candidate must not run semantic indexing.");
        Assert.True(harness.Worker.QueueSessionReindex(harness.Session.SessionId, harness.Profile.ProfileId));

        await harness.Worker.StartAsync();
        await harness.WaitForMonitorTicksAsync(3);

        Assert.False(harness.Worker.GetStatus().IsRunning);
        Assert.Equal(0, harness.Provider.TotalCallbackCount);
        Assert.Empty(harness.ActiveEmbeddings);

        await harness.Worker.StopAsync();
        Assert.Equal(0, harness.Worker.GetStatus().PendingItemCount);
    }

    [Fact]
    public async Task BackgroundService_CommitIsIdempotentOnlyForTheExactGeneration()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("An exact generation retry must not start duplicate workers.");
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);

        await harness.Worker.StartAsync();
        await harness.Worker.CommitGenerationAsync(generation);
        await harness.Worker.CommitGenerationAsync(generation);
        await harness.Worker.ActivateCommittedGenerationAsync();
        await harness.Worker.ActivateCommittedGenerationAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Worker.CommitGenerationAsync(new PackageRuntimeGeneration(Guid.NewGuid(), 2)));
        Assert.Equal(1, harness.Provider.BatchCallCount);
    }

    [Fact]
    public async Task BackgroundService_PrepareAndCommitRemainIdleUntilActivationAndExposeCompletion()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("A committed generation waits for background-service preparation.");
        var generation = new PackageRuntimeGeneration(Guid.NewGuid(), 1);

        await harness.Worker.CommitGenerationAsync(generation);

        Assert.False(harness.Worker.GetStatus().IsRunning);
        Assert.True(harness.Worker.GenerationCompletion.IsCompletedSuccessfully);

        await harness.Worker.StartAsync();
        Assert.False(harness.Worker.GetStatus().IsRunning);

        await harness.Worker.ActivateCommittedGenerationAsync();
        var generationCompletion = harness.Worker.GenerationCompletion;
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1);

        Assert.True(harness.Worker.GetStatus().IsRunning);
        Assert.False(generationCompletion.IsCompleted);

        await harness.Worker.StopAsync();
        await generationCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(harness.Worker.GenerationCompletion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task BackgroundService_CanceledPreparationDoesNotCommitStateOrPreventRetry()
    {
        await using var harness = new IndexingHarness();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Worker.StartAsync(cancellation.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Worker.ActivateCommittedGenerationAsync());

        await harness.StartWorkerAsync();
        Assert.True(harness.Worker.GetStatus().IsRunning);
    }

    [Fact]
    public async Task BackgroundService_ShutdownCleansPreparedOnlyAndCommittedOnlyStates()
    {
        await using var harness = new IndexingHarness();

        await harness.Worker.StartAsync();
        await harness.Worker.StopAsync();

        await harness.Worker.CommitGenerationAsync(new PackageRuntimeGeneration(Guid.NewGuid(), 1));
        await harness.Worker.StopAsync();

        await harness.StartWorkerAsync();
        Assert.True(harness.Worker.GetStatus().IsRunning);
    }

    [Fact]
    public async Task BackgroundService_RepeatedMonitorTicks_DoNotCallProviderForCurrentSession()
    {
        // Expiring the configuration cache legitimately rechecks provider identity.
        // This case tests steady-state monitor ticks with the normal cache policy.
        await using var harness = new IndexingHarness(useProductionConfigurationCache: true);
        harness.AddMemory("A durable memory that is already semantically current.");
        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1
                                   && harness.Worker.GetStatus().PendingItemCount == 0);
        var callCount = harness.Provider.BatchCallCount;
        var uploadedTextCount = harness.Provider.UploadedTextCount;
        var totalCallbackCount = harness.Provider.TotalCallbackCount;
        var processedCount = harness.Worker.GetStatus().ProcessedItemCount;

        await harness.WaitForMonitorTicksAsync(4);

        Assert.Equal(totalCallbackCount, harness.Provider.TotalCallbackCount);
        Assert.Equal(callCount, harness.Provider.BatchCallCount);
        Assert.Equal(uploadedTextCount, harness.Provider.UploadedTextCount);
        Assert.Equal(processedCount, harness.Worker.GetStatus().ProcessedItemCount);
    }

    [Fact]
    public async Task BackgroundService_RestartWithCurrentDurableState_DoesNotCallProvider()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("A durable memory whose semantic state survives restart.");
        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1
                                   && harness.Worker.GetStatus().PendingItemCount == 0);
        await harness.Worker.StopAsync();
        var callCount = harness.Provider.BatchCallCount;
        var uploadedTextCount = harness.Provider.UploadedTextCount;

        await harness.RestartWorkerAsync();
        await harness.StartWorkerAsync();
        await harness.WaitForMonitorTicksAsync(4);

        Assert.Equal(callCount, harness.Provider.BatchCallCount);
        Assert.Equal(uploadedTextCount, harness.Provider.UploadedTextCount);
        Assert.Equal(0, harness.Worker.GetStatus().ProcessedItemCount);
    }

    [Fact]
    public async Task BackgroundService_NeverMode_SuppressesAutomaticWorkButAllowsExplicitReindex()
    {
        await using var harness = new IndexingHarness();
        await harness.SetSettingAsync("semantic.reindex.mode", "never");
        harness.AddMemory("A missing embedding must remain missing in Never mode.");

        await harness.StartWorkerAsync();
        await harness.WaitForMonitorTicksAsync(4);

        Assert.Equal(0, harness.Provider.TotalCallbackCount);
        Assert.Equal(0, harness.Provider.BatchCallCount);
        Assert.Equal(0, harness.Provider.UploadedTextCount);
        Assert.Empty(harness.ActiveEmbeddings);

        Assert.True(harness.Worker.QueueSessionReindex(harness.Session.SessionId, harness.Profile.ProfileId));
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1);

        Assert.Equal(1, harness.Provider.BatchCallCount);
        Assert.Equal(1, harness.Provider.UploadedTextCount);
    }

    [Fact]
    public async Task BackgroundService_LazyMode_DefersEveryProviderCallbackUntilRecall()
    {
        await using var harness = new IndexingHarness();
        await harness.SetSettingAsync("semantic.reindex.mode", "lazy");
        var memory = harness.AddMemory("Lazy mode indexes this memory only when recall needs it.");

        await harness.StartWorkerAsync();
        await harness.WaitForMonitorTicksAsync(4);

        Assert.Equal(0, harness.Provider.TotalCallbackCount);
        Assert.Empty(harness.ActiveEmbeddings);

        var scores = await harness.Backend.ScoreSemanticAsync(
            harness.Profile.ProfileId,
            [memory],
            "When is this memory indexed?");

        Assert.True(harness.Provider.TotalCallbackCount > 0);
        Assert.Single(harness.ActiveEmbeddings);
        Assert.Single(scores);
    }

    [Fact]
    public async Task BackgroundService_ModeChangeDuringProviderCallStopsFurtherCallsAndActivation()
    {
        await using var harness = new IndexingHarness();
        await harness.SetSettingAsync("semantic.batchSize", "1");
        harness.AddMemory("The first automatic batch is stopped before activation.");
        harness.AddMemory("The second automatic batch must never reach the provider.");
        harness.Provider.Mode = EmbeddingProviderMode.WaitForRelease;

        await harness.StartWorkerAsync();
        await harness.Provider.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await harness.SetSettingAsync("semantic.reindex.mode", "never");
        var callbacksAtDisable = harness.Provider.TotalCallbackCount;
        harness.Provider.ReleaseGeneration();
        await WaitUntilAsync(() => harness.Worker.GetStatus().PendingItemCount == 0);

        Assert.Equal(1, harness.Provider.BatchCallCount);
        Assert.Equal(callbacksAtDisable, harness.Provider.TotalCallbackCount);
        Assert.Empty(harness.ActiveEmbeddings);
    }

    [Fact]
    public async Task BackgroundService_ReconcilesContentProjectionSettingsAndModelChangesOnlyWhenChanged()
    {
        await using var harness = new IndexingHarness();
        var memory = harness.AddMemory("The project uses " + new string('c', 320));
        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1
                                   && harness.Worker.GetStatus().PendingItemCount == 0);

        var beforeContentChange = harness.Provider.BatchCallCount;
        harness.Store.UpdateMemory(memory.MemoryId, memory.Category, "The project uses " + new string('a', 320), "Changed source content.");
        await WaitUntilAsync(() => harness.Provider.BatchCallCount > beforeContentChange
                                   && harness.ActiveEmbeddings[memory.MemoryId].MemoryRevision
                                   == harness.Store.GetMemory(memory.MemoryId)!.MemoryRevision);

        var beforeProjectionSettingChange = harness.Provider.BatchCallCount;
        var beforeProjectionHash = harness.ActiveEmbeddings[memory.MemoryId].CanonicalTextHash;
        await harness.SetSettingAsync("semantic.maxCanonicalTextChars", "128");
        await WaitUntilAsync(() => harness.Provider.BatchCallCount > beforeProjectionSettingChange
                                   && harness.Worker.GetStatus().PendingItemCount == 0
                                   && harness.ActiveEmbeddings[memory.MemoryId].CanonicalTextHash != beforeProjectionHash,
            () => $"Worker={System.Text.Json.JsonSerializer.Serialize(harness.Worker.GetStatus())}; generations={System.Text.Json.JsonSerializer.Serialize(harness.Store.ListActiveEmbeddingGenerations(harness.Session.SessionId))}");

        var beforeBindingSettingChange = harness.Provider.BatchCallCount;
        var beforeConfiguration = harness.Store.ListActiveEmbeddingGenerations(harness.Session.SessionId).Single().ConfigurationFingerprint;
        harness.RuntimeCatalog.SetEmbeddingSettings("{\"vectorSpace\":\"alternate\"}");
        await WaitUntilAsync(() => harness.Provider.BatchCallCount > beforeBindingSettingChange
                                   && harness.Worker.GetStatus().PendingItemCount == 0
                                   && harness.Store.ListActiveEmbeddingGenerations(harness.Session.SessionId)
                                       .Any(generation => generation.ConfigurationFingerprint != beforeConfiguration),
            () => $"Worker={System.Text.Json.JsonSerializer.Serialize(harness.Worker.GetStatus())}; generations={System.Text.Json.JsonSerializer.Serialize(harness.Store.ListActiveEmbeddingGenerations(harness.Session.SessionId))}");

        var beforeModelChange = harness.Provider.BatchCallCount;
        harness.RuntimeCatalog.SetEmbeddingModel("test-embedding-model-v2");
        await WaitUntilAsync(() => harness.Provider.BatchCallCount > beforeModelChange
                                   && harness.ActiveEmbeddings.Count == 1);
        await WaitUntilAsync(() => harness.Worker.GetStatus().PendingItemCount == 0);
        var currentCallCount = harness.Provider.BatchCallCount;

        await harness.WaitForMonitorTicksAsync(3);

        Assert.All(harness.ActiveEmbeddings.Values, embedding =>
            Assert.Equal("test-embedding-model-v2", embedding.ModelId));
        Assert.Equal(currentCallCount, harness.Provider.BatchCallCount);
    }

    [Fact]
    public async Task BackgroundService_ProviderSpaceIdentityChange_InvalidatesDurableGeneration()
    {
        await using var harness = new IndexingHarness();
        var memory = harness.AddMemory("Provider endpoint identity participates in the vector-space fingerprint.");
        await harness.StartWorkerAsync();
        await harness.WaitForSuccessfulIndexingAsync(previousBatchCallCount: 0);
        Assert.Equal(memory.MemoryId, Assert.Single(harness.ActiveEmbeddings).Key);
        var previousGeneration = Assert.Single(harness.Store.ListActiveEmbeddingGenerations(harness.Session.SessionId));
        var previousCallCount = harness.Provider.BatchCallCount;

        harness.Provider.SpaceIdentity = "test-space-v2";

        await harness.WaitForSuccessfulIndexingAsync(previousCallCount);
        Assert.Equal(memory.MemoryId, Assert.Single(harness.ActiveEmbeddings).Key);
        var generation = Assert.Single(harness.Store.ListActiveEmbeddingGenerations(harness.Session.SessionId));
        Assert.NotEqual(previousGeneration.GenerationId, generation.GenerationId);
        Assert.NotEqual(previousGeneration.ConfigurationFingerprint, generation.ConfigurationFingerprint);
        var currentCallCount = harness.Provider.BatchCallCount;
        await harness.WaitForMonitorTicksAsync(3);
        Assert.Equal(currentCallCount, harness.Provider.BatchCallCount);
    }

    [Fact]
    public async Task BackgroundService_ReusesSelectedProviderGenerationInsteadOfSessionLatest()
    {
        await using var harness = new IndexingHarness();
        var memory = harness.AddMemory("Each configured provider keeps its own active generation.");
        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.GetEmbeddings("test-embedding-provider").Count == 1);

        var alternate = new ControlledEmbeddingProvider("alternate-embedding-provider");
        harness.AddProvider(alternate);
        harness.RuntimeCatalog.SetEmbeddingProvider("alternate-embedding-provider");
        await WaitUntilAsync(() => harness.GetEmbeddings("alternate-embedding-provider").Count == 1);

        var originalCallCount = harness.Provider.BatchCallCount;
        harness.RuntimeCatalog.SetEmbeddingProvider("TEST-EMBEDDING-PROVIDER");
        await harness.WaitForMonitorTicksAsync(4);

        Assert.Equal(originalCallCount, harness.Provider.BatchCallCount);
        Assert.Single(harness.GetEmbeddings("TEST-EMBEDDING-PROVIDER"));
        Assert.Equal("test-embedding-provider", Assert.Single(harness.GetEmbeddings("test-embedding-provider")).Value.ProviderId);

        await harness.SetSettingAsync("semantic.reindex.mode", "never");
        var originalCallbacks = harness.Provider.TotalCallbackCount;
        var alternateCallbacks = alternate.TotalCallbackCount;
        SeedInactiveAndStagingEmbeddings(harness.Store.DatabasePath, memory.MemoryId, harness.Session.SessionId);
        harness.Store.SetState(memory.MemoryId, MemoryLocalStore.ForgottenState, "Retracted across providers.");
        await WaitUntilAsync(() => harness.GetEmbeddings("test-embedding-provider").Count == 0
                                   && harness.GetEmbeddings("alternate-embedding-provider").Count == 0
                                   && CountAllEmbeddings(harness.Store.DatabasePath, memory.MemoryId) == 0
                                   && CountStagingGenerations(harness.Store.DatabasePath, harness.Session.SessionId) == 0);
        Assert.Equal(originalCallbacks, harness.Provider.TotalCallbackCount);
        Assert.Equal(alternateCallbacks, alternate.TotalCallbackCount);
    }

    [Fact]
    public async Task BackgroundService_PartialFailure_RetriesOnlyRemainingWorkThenStopsCallingProvider()
    {
        await using var harness = new IndexingHarness();
        await harness.SetSettingAsync("semantic.batchSize", "1");
        harness.AddMemory("Existing current memory.");
        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1
                                   && harness.Worker.GetStatus().PendingItemCount == 0);

        const string firstNewContent = "First missing memory survives a later batch failure.";
        const string secondNewContent = "Second missing memory is retried after the partial failure.";
        harness.Provider.FailOnBatchCall = harness.Provider.BatchCallCount + 2;
        harness.AddMemory(firstNewContent);
        harness.AddMemory(secondNewContent);

        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 3
                                   && harness.Worker.GetStatus().PendingItemCount == 0);

        var newMemoryRequestCounts = new[]
        {
            harness.Provider.CountRequestsContaining(firstNewContent),
            harness.Provider.CountRequestsContaining(secondNewContent),
        };
        Assert.Equal([1, 2], newMemoryRequestCounts.Order().ToArray());
        var completedCallCount = harness.Provider.BatchCallCount;
        await harness.WaitForMonitorTicksAsync(4);
        Assert.Equal(completedCallCount, harness.Provider.BatchCallCount);
    }

    [Fact]
    public async Task BackgroundService_RetractionPrunesEmbeddingPromptlyWithoutProviderCallEvenInNeverMode()
    {
        await using var harness = new IndexingHarness();
        var removed = harness.AddMemory("This memory will be retracted.");
        var retained = harness.AddMemory("This memory remains active.");
        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 2
                                   && harness.Worker.GetStatus().PendingItemCount == 0);
        await harness.SetSettingAsync("semantic.reindex.mode", "never");
        var callCount = harness.Provider.BatchCallCount;
        var uploadedTextCount = harness.Provider.UploadedTextCount;
        var totalCallbackCount = harness.Provider.TotalCallbackCount;

        harness.Store.SetState(removed.MemoryId, MemoryLocalStore.ForgottenState, "Retracted by test.");
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1);

        Assert.True(harness.ActiveEmbeddings.ContainsKey(retained.MemoryId));
        Assert.False(harness.ActiveEmbeddings.ContainsKey(removed.MemoryId));
        Assert.Equal(callCount, harness.Provider.BatchCallCount);
        Assert.Equal(uploadedTextCount, harness.Provider.UploadedTextCount);
        Assert.Equal(totalCallbackCount, harness.Provider.TotalCallbackCount);

        harness.Store.DeleteSessionData(harness.Session.SessionId);
        await harness.WaitForMonitorTicksAsync(2);
        Assert.Empty(harness.ActiveEmbeddings);
        Assert.Equal(callCount, harness.Provider.BatchCallCount);
        Assert.Equal(totalCallbackCount, harness.Provider.TotalCallbackCount);
    }

    [Fact]
    public async Task BackgroundService_SaturatedBoundedQueue_RetainsEveryUniqueWorkKey()
    {
        await using var harness = new IndexingHarness(queueCapacity: 2);
        var memoryId = Guid.NewGuid();

        for (var index = 0; index < 20; index++)
        {
            Assert.True(harness.Worker.QueueMemoryIndex(index == 0 ? memoryId : Guid.NewGuid(), harness.Profile.ProfileId));
        }

        Assert.True(harness.Worker.QueueSessionReindex(harness.Session.SessionId, harness.Profile.ProfileId));
        Assert.Equal(21, harness.Worker.GetStatus().PendingItemCount);

        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.Worker.GetStatus().PendingItemCount == 0);

        Assert.True(harness.Worker.GetStatus().ProcessedItemCount >= 21);
    }

    [Fact]
    public async Task BackgroundService_DisposeAsync_AwaitsCanceledWorker()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("A memory whose embedding blocks.");
        harness.Provider.Mode = EmbeddingProviderMode.WaitForCancellation;
        await harness.StartWorkerAsync();
        await harness.Provider.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await harness.Worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(harness.Provider.CancellationObserved);
        Assert.False(harness.Worker.GetStatus().IsRunning);
        Assert.Equal(0, harness.Worker.GetStatus().PendingItemCount);
    }

    [Fact]
    public async Task BackgroundService_StopHonorsDeadlineWhileWorkerDrains()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("A non-cooperative embedding request must not overrun shutdown.");
        harness.Provider.Mode = EmbeddingProviderMode.IgnoreCancellationUntilRelease;
        await harness.StartWorkerAsync();
        await harness.Provider.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Worker.StopAsync(deadline.Token));

        harness.Provider.ReleaseGeneration();
        await harness.Worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(harness.Worker.GetStatus().IsRunning);
    }

    [Fact]
    public async Task LifecycleDisposal_DoesNotRetryNonCooperativeShutdownWithoutDeadline()
    {
        var harness = new IndexingHarness();
        try
        {
            harness.AddMemory("A non-cooperative embedding request must not block composition disposal.");
            harness.Provider.Mode = EmbeddingProviderMode.IgnoreCancellationUntilRelease;
            await harness.StartWorkerAsync();
            await harness.Provider.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.Worker.StopAsync(deadline.Token));
            await harness.Worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(500));

            Assert.Contains(
                "shutdown deadline",
                harness.Worker.GetStatus().LastFailureMessage,
                StringComparison.OrdinalIgnoreCase);
            harness.Provider.ReleaseGeneration();
            await harness.Worker.GenerationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            harness.Provider.ReleaseGeneration();
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task AbandonedShutdown_ObservesAndReportsLateWorkerFailure()
    {
        var harness = new IndexingHarness();
        try
        {
            harness.AddMemory("A late fatal shutdown failure must be observed.");
            harness.Provider.Mode = EmbeddingProviderMode.IgnoreCancellationUntilReleaseThenFatal;
            await harness.StartWorkerAsync();
            await harness.Provider.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.Worker.StopAsync(deadline.Token));
            await harness.Worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(500));
            harness.Provider.ReleaseGeneration();

            await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                harness.Worker.GenerationCompletion.WaitAsync(TimeSpan.FromSeconds(2)));
            await WaitUntilAsync(() => harness.Worker.GetStatus().LastFailureMessage?.Contains(
                "failed during shutdown",
                StringComparison.OrdinalIgnoreCase) == true);
        }
        finally
        {
            harness.Provider.ReleaseGeneration();
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task BackgroundService_FatalProviderFailureFaultsGenerationCompletion()
    {
        var harness = new IndexingHarness();
        try
        {
            harness.AddMemory("A fatal provider failure must fault the active generation.");
            harness.Provider.Mode = EmbeddingProviderMode.Fatal;
            await harness.StartWorkerAsync();

            await Assert.ThrowsAsync<OutOfMemoryException>(() =>
                harness.Worker.GenerationCompletion.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            await Assert.ThrowsAsync<OutOfMemoryException>(() => harness.DisposeAsync().AsTask());
        }
    }

    [Fact]
    public async Task ProviderRetirement_CancelsInFlightLeaseAndPreventsLaterCallbacks()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("Provider retirement cancels this in-flight embedding request.");
        harness.Provider.Mode = EmbeddingProviderMode.WaitForCancellation;

        var indexing = harness.ReindexAsync();
        await harness.Provider.GenerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        harness.RemoveProvider(harness.Provider);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => indexing);
        Assert.True(harness.Provider.CancellationObserved);
        var callbackCount = harness.Provider.TotalCallbackCount;

        Assert.Equal(0, await harness.ReindexAsync());
        Assert.Equal(callbackCount, harness.Provider.TotalCallbackCount);
    }

    [Fact]
    public async Task BackgroundService_TransientFailuresRetryWithBoundedBackoff()
    {
        await using var harness = new IndexingHarness();
        harness.AddMemory("A memory that succeeds after transient provider failures.");
        harness.Provider.FailuresRemaining = 2;

        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.ActiveEmbeddings.Count == 1
                                   && harness.Worker.GetStatus().PendingItemCount == 0);

        var status = harness.Worker.GetStatus();
        Assert.True(status.ProcessedItemCount >= 3);
        Assert.Null(status.LastFailureMessage);
    }

    [Fact]
    public async Task BackgroundService_PersistentFailure_EntersCooldownWithoutMonitorHotLoop()
    {
        await using var harness = new IndexingHarness(monitorInterval: TimeSpan.FromMilliseconds(500));
        harness.AddMemory("A memory whose provider remains unavailable.");
        harness.Provider.Mode = EmbeddingProviderMode.Fail;

        await harness.StartWorkerAsync();
        await WaitUntilAsync(() => harness.Worker.GetStatus().PendingItemCount == 0
                                   && harness.Worker.GetStatus().LastFailureMessage is not null);

        Assert.Equal(4, harness.Provider.BatchCallCount);
        await harness.WaitForMonitorTicksAsync(3);
        Assert.Equal(4, harness.Provider.BatchCallCount);
        Assert.Empty(harness.ActiveEmbeddings);
    }

    [Fact]
    public async Task Reindex_RestartResumesSourceFencedStagingGeneration()
    {
        await using var harness = new IndexingHarness();
        await harness.SetSettingAsync("semantic.batchSize", "1");
        const string firstContent = "The first staged embedding survives process restart.";
        const string secondContent = "Only the failed staged embedding is requested again.";
        harness.AddMemory(firstContent);
        harness.AddMemory(secondContent);
        harness.Provider.FailOnBatchCall = 2;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.ReindexAsync());
        Assert.Empty(harness.ActiveEmbeddings);
        Assert.Equal(1, CountStagingEmbeddings(harness.Store.DatabasePath));

        await harness.RestartWorkerAsync();
        await harness.ReindexAsync();

        Assert.Equal(
            [1, 2],
            new[]
            {
                harness.Provider.CountRequestsContaining(firstContent),
                harness.Provider.CountRequestsContaining(secondContent),
            }.Order().ToArray());
        Assert.Equal(2, harness.ActiveEmbeddings.Count);
        Assert.Equal(0, CountStagingEmbeddings(harness.Store.DatabasePath));
    }

    private static int CountStagingEmbeddings(string databasePath)
    {
        using var connection = new SqliteConnection(MemoryDatabase.CreateConnectionString(databasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM SessionMemoryEmbeddings embedding
            INNER JOIN SessionMemoryEmbeddingGenerations generation
                ON generation.GenerationId = embedding.GenerationId
            WHERE generation.State = 'Staging';
            """;
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static int CountStagingGenerations(string databasePath, Guid sessionId)
    {
        using var connection = new SqliteConnection(MemoryDatabase.CreateConnectionString(databasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM SessionMemoryEmbeddingGenerations WHERE SessionId = $sessionId AND State = 'Staging';";
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString());
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static int CountAllEmbeddings(string databasePath, Guid memoryId)
    {
        using var connection = new SqliteConnection(MemoryDatabase.CreateConnectionString(databasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM SessionMemoryEmbeddings WHERE MemoryId = $memoryId;";
        command.Parameters.AddWithValue("$memoryId", memoryId.ToString());
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void SeedInactiveAndStagingEmbeddings(string databasePath, Guid memoryId, Guid sessionId)
    {
        using var connection = new SqliteConnection(MemoryDatabase.CreateConnectionString(databasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SessionMemoryEmbeddingGenerations
                (GenerationId, SessionId, ProviderId, ModelId, State, ExpectedMemoryCount, CreatedAtUtc, CompletedAtUtc,
                 ConfigurationFingerprint, SourceFingerprint, MaxCanonicalTextChars)
            VALUES
                ('inactive-generation', $sessionId, 'inactive-provider', 'inactive-model', 'Complete', 1, $now, $now,
                 'inactive-config', NULL, NULL),
                ('staging-generation', $sessionId, 'staging-provider', 'staging-model', 'Staging', 1, $now, NULL,
                 'staging-config', 'staging-source', 1200);
            INSERT INTO SessionMemoryEmbeddings
                (GenerationId, MemoryId, SessionId, ProviderId, ModelId, CanonicalTextHash, Dimensions, VectorJson,
                 CreatedAtUtc, UpdatedAtUtc, MemoryRevision)
            SELECT 'inactive-generation', MemoryId, SessionId, 'inactive-provider', 'inactive-model', CanonicalTextHash,
                   Dimensions, VectorJson, CreatedAtUtc, UpdatedAtUtc, MemoryRevision
            FROM SessionMemoryEmbeddings
            WHERE MemoryId = $memoryId
            LIMIT 1;
            INSERT INTO SessionMemoryEmbeddings
                (GenerationId, MemoryId, SessionId, ProviderId, ModelId, CanonicalTextHash, Dimensions, VectorJson,
                 CreatedAtUtc, UpdatedAtUtc, MemoryRevision)
            SELECT 'staging-generation', MemoryId, SessionId, 'staging-provider', 'staging-model', CanonicalTextHash,
                   Dimensions, VectorJson, CreatedAtUtc, UpdatedAtUtc, MemoryRevision
            FROM SessionMemoryEmbeddings
            WHERE MemoryId = $memoryId
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString());
        command.Parameters.AddWithValue("$memoryId", memoryId.ToString());
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static IReadOnlyList<string> Snapshot(IndexingHarness harness)
        => harness.ActiveEmbeddings.Values
            .OrderBy(item => item.MemoryId)
            .Select(item => $"{item.MemoryId:N}:{string.Join(',', item.Values)}")
            .ToArray();

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? diagnostic = null)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(condition(), "The semantic indexing condition was not reached before the timeout. " + diagnostic?.Invoke());
    }

    private sealed class IndexingHarness : IAsyncDisposable
    {
        private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "sunder-memory-indexing-tests", Guid.NewGuid().ToString("N"));
        private readonly TestPackageContext _context;
        private readonly FakeServiceCatalog<IRuntimeCatalogService> _runtimeServices;
        private readonly FakeServiceCatalog<IEmbeddingProviderService> _embeddingServices;
        private readonly Dictionary<ControlledEmbeddingProvider, Sunder.Sdk.Services.ServiceProvider<IEmbeddingProviderService>> _embeddingProviders = [];
        private readonly int _queueCapacity;
        private readonly TimeSpan _monitorInterval;
        private readonly TimeSpan? _configurationCacheDuration;
        private long _runtimeGeneration;

        public IndexingHarness(int queueCapacity = 8, TimeSpan? monitorInterval = null, bool useProductionConfigurationCache = false)
        {
            _queueCapacity = queueCapacity;
            _monitorInterval = monitorInterval ?? TimeSpan.FromMilliseconds(40);
            _configurationCacheDuration = useProductionConfigurationCache ? null : TimeSpan.FromMilliseconds(500);
            var now = DateTimeOffset.UtcNow;
            Session = new AgentSessionRecord
            {
                SessionId = Guid.NewGuid(), Title = "Test Session", State = AgentSessionState.Active,
                CreatedAtUtc = RpcTimestamp(now), UpdatedAtUtc = RpcTimestamp(now),
            };
            var profile = new AgentProfileRecord
            {
                ProfileId = "profile-memory-test", DisplayName = "Memory Test", IsInternal = false,
                EmbeddingProviderId = "test-embedding-provider", EmbeddingModelId = "test-embedding-model",
                CreatedAtUtc = RpcTimestamp(now), UpdatedAtUtc = RpcTimestamp(now),
            };
            _context = new TestPackageContext(_rootPath);
            _context.MutableSettings.SetValueAsync("semantic.reindex.mode", "eager").GetAwaiter().GetResult();
            RuntimeCatalog = new TestRuntimeCatalog(Session, profile);
            _runtimeServices = new FakeServiceCatalog<IRuntimeCatalogService>(
                CurrentPublicRpcDescriptors.Get(RegressionTestBindings.RuntimeCatalog));
            _runtimeServices.Add(RuntimeCatalog);
            Provider = new ControlledEmbeddingProvider("test-embedding-provider");
            _embeddingServices = new FakeServiceCatalog<IEmbeddingProviderService>(
                CurrentPublicRpcDescriptors.Get(RegressionTestBindings.EmbeddingProviders));
            _embeddingProviders.Add(Provider, _embeddingServices.Add(Provider));
            Store = new MemoryLocalStore(_context);
            (Backend, Worker) = CreateIndexingServices();
        }

        public AgentSessionRecord Session { get; }
        public AgentProfileRecord Profile => RuntimeCatalog.Profile;
        public TestRuntimeCatalog RuntimeCatalog { get; }
        public ControlledEmbeddingProvider Provider { get; }
        public MemoryLocalStore Store { get; private set; }
        public SemanticMemoryRetrievalBackend Backend { get; private set; }
        public SemanticMemoryIndexingBackgroundService Worker { get; private set; }

        public IReadOnlyDictionary<Guid, StoredMemoryEmbeddingRecord> ActiveEmbeddings
            => Store.ListEmbeddings(Session.SessionId, "test-embedding-provider", Profile.EmbeddingModelId!);

        public IReadOnlyDictionary<Guid, StoredMemoryEmbeddingRecord> GetEmbeddings(string providerId)
            => Store.ListEmbeddings(Session.SessionId, providerId, Profile.EmbeddingModelId!);

        public void AddProvider(ControlledEmbeddingProvider provider)
            => _embeddingProviders.Add(provider, _embeddingServices.Add(provider));

        public void RemoveProvider(ControlledEmbeddingProvider provider)
        {
            if (_embeddingProviders.Remove(provider, out var entry)) _embeddingServices.Retire(entry);
        }

        public StoredMemoryRecord AddMemory(string content)
            => Store.UpsertMemory(new MemoryUpsertRequest(
                Session.SessionId,
                "remembered-fact",
                content,
                content.ToLowerInvariant(),
                "Indexing fixture evidence.",
                Guid.NewGuid(),
                false,
                0.8f,
               0.9f));

        public MemoryLocalStore ReopenStore() => new(_context);

        public Task SetSettingAsync(string key, string value) => _context.MutableSettings.SetValueAsync(key, value);

        public async Task WaitForSuccessfulIndexingAsync(int previousBatchCallCount)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveStatus()
            {
                if (Provider.BatchCallCount > previousBatchCallCount
                    && Worker.GetStatus() is { PendingItemCount: 0, LastSuccessfulRunAtUtc: not null, LastFailureAtUtc: null })
                {
                    completed.TrySetResult();
                }
            }

            Worker.StatusChanged += ObserveStatus;
            try
            {
                ObserveStatus();
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException(
                    $"Indexing did not finish after {previousBatchCallCount} provider batches. "
                    + $"Observed {Provider.BatchCallCount} batches; worker status: {Worker.GetStatus()}.",
                    error);
            }
            finally
            {
                Worker.StatusChanged -= ObserveStatus;
            }
        }

        public Task WaitForMonitorTicksAsync(int count)
            => Task.Delay(TimeSpan.FromMilliseconds(_monitorInterval.TotalMilliseconds * count + 50));

        public async Task StartWorkerAsync()
        {
            await Worker.StartAsync();
            await Worker.CommitGenerationAsync(new PackageRuntimeGeneration(
                Guid.NewGuid(),
                Interlocked.Increment(ref _runtimeGeneration)));
            await Worker.ActivateCommittedGenerationAsync();
        }

        public async Task RestartWorkerAsync()
        {
            await Worker.DisposeAsync();
            await Store.DisposeAsync();
            Store = new MemoryLocalStore(_context);
            (Backend, Worker) = CreateIndexingServices();
        }

        public Task<int> ReindexAsync(CancellationToken cancellationToken = default)
            => Backend.ReindexSessionAsync(
                Session.SessionId,
                Profile.ProfileId,
                Store.ListMemories(Session.SessionId),
                cancellationToken);

        public SemanticModelRuntimeResolver CreateResolver()
            => new(_runtimeServices, _embeddingServices, new MemorySemanticSettingsService(_context),
                configurationCacheDuration: _configurationCacheDuration);

        private (SemanticMemoryRetrievalBackend Backend, SemanticMemoryIndexingBackgroundService Worker) CreateIndexingServices()
        {
            var settings = new MemorySemanticSettingsService(_context);
            var resolver = new SemanticModelRuntimeResolver(
                _runtimeServices,
                _embeddingServices,
                settings,
                configurationCacheDuration: _configurationCacheDuration);
            var backend = new SemanticMemoryRetrievalBackend(Store, resolver, settings);
            var worker = new SemanticMemoryIndexingBackgroundService(
                Store,
                resolver,
                settings,
                backend,
                new SemanticMemoryMetricsService(),
                _queueCapacity,
                _monitorInterval);
            return (backend, worker);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Worker.DisposeAsync();
            }
            finally
            {
                await _runtimeServices.DisposeAsync();
                await _embeddingServices.DisposeAsync();
                await Store.DisposeAsync();
                if (Directory.Exists(_rootPath))
                {
                    Directory.Delete(_rootPath, recursive: true);
                }
            }
        }
    }

    private enum EmbeddingProviderMode
    {
        Success,
        Fail,
        WaitForCancellation,
        WaitForRelease,
        IgnoreCancellationUntilRelease,
        IgnoreCancellationUntilReleaseThenFatal,
        Fatal,
    }

    private sealed class ControlledEmbeddingProvider(string providerId) : IEmbeddingProviderService
    {
        private readonly ConcurrentQueue<string> _requests = new();
        private readonly AgentEmbeddingProviderDescriptor _descriptor = new()
        {
            ProviderId = providerId, DisplayName = "Controlled Embeddings", SupportedAuthModes = [],
        };
        private int _descriptorCallCount;
        private int _availableModelsCallCount;
        private int _identityCallCount;
        private int _readinessCallCount;
        private int _singleCallCount;
        private int _batchCallCount;
        private int _uploadedTextCount;

        private AgentEmbeddingProviderDescriptor Descriptor
        {
            get
            {
                Interlocked.Increment(ref _descriptorCallCount);
                return _descriptor;
            }
        }
        public EmbeddingProviderMode Mode { get; set; }
        public int VectorVersion { get; set; } = 1;
        public int FailuresRemaining { get; set; }
        public int FailOnBatchCall { get; set; }
        public bool CancellationObserved { get; private set; }
        public TaskCompletionSource GenerationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource GenerationRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BatchCallCount => Volatile.Read(ref _batchCallCount);
        public int UploadedTextCount => Volatile.Read(ref _uploadedTextCount);
        public int TotalCallbackCount => Volatile.Read(ref _descriptorCallCount)
                                         + Volatile.Read(ref _availableModelsCallCount)
                                         + Volatile.Read(ref _identityCallCount)
                                         + Volatile.Read(ref _readinessCallCount)
                                         + Volatile.Read(ref _singleCallCount)
                                         + Volatile.Read(ref _batchCallCount);
        public string SpaceIdentity { get; set; } = "test-space-v1";

        public void ReleaseGeneration() => GenerationRelease.TrySetResult();

        public ValueTask<AgentEmbeddingProviderDescriptor> DescribeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Descriptor);
        }

        public ValueTask<IReadOnlyList<AgentEmbeddingModelDescriptor>> ListModelsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _availableModelsCallCount);
            return ValueTask.FromResult<IReadOnlyList<AgentEmbeddingModelDescriptor>>(
            [
                new AgentEmbeddingModelDescriptor { ModelId = "test-embedding-model", DisplayName = "Test Embedding Model", Dimensions = 2, IsRecommended = true },
                new AgentEmbeddingModelDescriptor { ModelId = "test-embedding-model-v2", DisplayName = "Test Embedding Model V2", Dimensions = 2, IsRecommended = false },
            ]);
        }

        public ValueTask<string> SpaceIdentityAsync(
            string modelId,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _identityCallCount);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(SpaceIdentity);
        }

        public ValueTask<AgentEmbeddingProviderReadiness> GetReadinessAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readinessCallCount);
            return ValueTask.FromResult(new AgentEmbeddingProviderReadiness
            {
                ProviderId = providerId, Status = MemoryModels.AgentProviderReadinessStatus.Ready, Message = "Ready.",
            });
        }

        public async ValueTask<AgentEmbeddingGenerationResult?> GenerateAsync(
            MemoryModels.CYounics_Ai_Agent_Embedding_Provider_EmbeddingProviderGenerateRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _singleCallCount);
            return (await GenerateBatchCoreAsync(request.ModelId, [request.Text], cancellationToken))[0];
        }

        public ValueTask<IReadOnlyList<AgentEmbeddingGenerationResult?>> GenerateBatchAsync(
            MemoryModels.CYounics_Ai_Agent_Embedding_Provider_EmbeddingProviderGenerateBatchRequest request,
            CancellationToken cancellationToken = default)
            => GenerateBatchCoreAsync(request.ModelId, request.Texts, cancellationToken);

        private async ValueTask<IReadOnlyList<AgentEmbeddingGenerationResult?>> GenerateBatchCoreAsync(
            string modelId, IReadOnlyList<string> texts, CancellationToken cancellationToken)
        {
            var callNumber = Interlocked.Increment(ref _batchCallCount);
            foreach (var text in texts)
            {
                _requests.Enqueue(text);
            }
            GenerationStarted.TrySetResult();
            if (FailOnBatchCall == callNumber)
            {
                FailOnBatchCall = 0;
                throw new InvalidOperationException("Configured partial embedding generation failure.");
            }
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("Transient embedding generation failure.");
            }

            if (Mode == EmbeddingProviderMode.Fail)
            {
                throw new InvalidOperationException("Embedding generation failed for the reliability fixture.");
            }
            if (Mode == EmbeddingProviderMode.Fatal)
            {
                throw new OutOfMemoryException("Fatal embedding provider failure.");
            }

            if (Mode == EmbeddingProviderMode.WaitForCancellation)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    CancellationObserved = true;
                    throw;
                }
            }
            if (Mode == EmbeddingProviderMode.WaitForRelease)
            {
                await GenerationRelease.Task.WaitAsync(cancellationToken);
            }
            if (Mode is EmbeddingProviderMode.IgnoreCancellationUntilRelease
                or EmbeddingProviderMode.IgnoreCancellationUntilReleaseThenFatal)
            {
                await GenerationRelease.Task;
            }
            if (Mode == EmbeddingProviderMode.IgnoreCancellationUntilReleaseThenFatal)
            {
                throw new OutOfMemoryException("Late fatal embedding provider shutdown failure.");
            }

            Interlocked.Add(ref _uploadedTextCount, texts.Count);
            return texts.Select(text => (AgentEmbeddingGenerationResult?)new AgentEmbeddingGenerationResult
            {
                ModelId = modelId, Values = [VectorVersion, text.Length],
            }).ToArray();
        }

        public int CountRequestsContaining(string value)
            => _requests.Count(request => request.Contains(value, StringComparison.Ordinal));
    }

    private sealed class TestRuntimeCatalog : IRuntimeCatalogService
    {
        private readonly AgentSessionRecord _session;
        private string? _embeddingSettings;

        public TestRuntimeCatalog(AgentSessionRecord session, AgentProfileRecord profile)
        {
            _session = session;
            Profile = profile;
        }

        public AgentProfileRecord Profile { get; private set; }

        public event Action<Guid>? SessionChanged { add { } remove { } }
        public event Action<Guid, AgentTurnRecord>? TurnChanged { add { } remove { } }
        public event Action<string>? ProfileChanged;
        public event Action? ResetRequired { add { } remove { } }

        public IReadOnlyList<AgentSessionRecord> ListSessions() => [_session];
        public IReadOnlyList<AgentSessionRecord> ListSessionsForProfile(string profileId) => profileId == Profile.ProfileId ? [_session] : [];
        public IReadOnlyList<AgentSessionRecord> ListSessionsForWorkspace(string workspaceId) => [];
        public AgentSessionRecord? GetSession(Guid sessionId) => sessionId == _session.SessionId ? _session : null;
        public ValueTask<IReadOnlyList<AgentWorkspaceRecord>> ListWorkspacesAsync(
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentWorkspaceRecord>>([]);
        public ValueTask<AgentWorkspaceRecord?> GetWorkspaceAsync(
            string workspaceId,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<AgentWorkspaceRecord?>(null);
        public AgentProfileRecord? GetSessionProfile(Guid sessionId) => sessionId == _session.SessionId ? Profile : null;
        public AgentSessionContextCheckpointRecord? GetLatestSessionContextCheckpoint(Guid sessionId) => null;
        public AgentRunCheckpointRecord? GetLatestCheckpoint(Guid sessionId) => null;
        public IReadOnlyList<AgentTurnRecord> ListRecentTurns(Guid sessionId, int limit) => [];
        public IReadOnlyList<AgentTurnRecord> ListTurnsBefore(Guid sessionId, DateTimeOffset beforeCreatedAtUtc, Guid beforeTurnId, int limit) => [];
        public IReadOnlyList<AgentTurnRecord> ListTurnsAfter(Guid sessionId, DateTimeOffset afterCreatedAtUtc, Guid afterTurnId, int limit) => [];
        public IReadOnlyList<AgentProfileRecord> ListProfiles() => [Profile];
        public AgentProfileRecord? GetProfile(string profileId) => profileId == Profile.ProfileId ? Profile : null;
        public AgentProfileModelBindingRecord? GetSessionModelBinding(Guid sessionId, string capabilityKind)
            => sessionId == _session.SessionId ? GetModelBinding(Profile.ProfileId, capabilityKind) : null;

        public AgentProfileModelBindingRecord? GetModelBinding(string profileId, string capabilityKind)
        {
            return profileId == Profile.ProfileId
               && capabilityKind == "model.embedding"
               && Profile.EmbeddingProviderId is { } providerId
               && Profile.EmbeddingModelId is { } modelId
                ? new AgentProfileModelBindingRecord
                {
                    ProfileId = Profile.ProfileId, CapabilityKind = capabilityKind, ProviderId = providerId,
                    ModelId = modelId, SettingsJson = _embeddingSettings, UpdatedAtUtc = Profile.UpdatedAtUtc,
                 }
                 : null;
        }

        public void SetEmbeddingSettings(string? settings)
        {
            _embeddingSettings = settings;
            Profile = Profile with { UpdatedAtUtc = RpcTimestamp(DateTimeOffset.UtcNow) };
            ProfileChanged?.Invoke(Profile.ProfileId);
        }

        public void SetEmbeddingModel(string modelId)
        {
            Profile = Profile with
            {
                EmbeddingModelId = modelId,
                UpdatedAtUtc = RpcTimestamp(DateTimeOffset.UtcNow),
            };
            ProfileChanged?.Invoke(Profile.ProfileId);
        }

        public void SetEmbeddingProvider(string providerId)
        {
            Profile = Profile with
            {
                EmbeddingProviderId = providerId,
                UpdatedAtUtc = RpcTimestamp(DateTimeOffset.UtcNow),
            };
            ProfileChanged?.Invoke(Profile.ProfileId);
        }

        ValueTask<AgentRunCheckpointRecord?> IRuntimeCatalogService.GetLatestCheckpointAsync(Guid request, CancellationToken token)
            => ValueTask.FromResult<AgentRunCheckpointRecord?>(null);
        ValueTask<MemoryModels.AgentRunActivityUpdate?> IRuntimeCatalogService.GetRunActivityAsync(Guid request, CancellationToken token)
            => ValueTask.FromResult<MemoryModels.AgentRunActivityUpdate?>(null);
        ValueTask<AgentProfileModelBindingRecord?> IRuntimeCatalogService.GetModelBindingAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogGetModelBindingRequest request, CancellationToken token)
            => ValueTask.FromResult(GetModelBinding(request.ProfileId, request.CapabilityKind));
        ValueTask<AgentProfileRecord?> IRuntimeCatalogService.GetProfileAsync(string request, CancellationToken token)
            => ValueTask.FromResult(GetProfile(request));
        ValueTask<AgentSessionRecord?> IRuntimeCatalogService.GetSessionAsync(Guid request, CancellationToken token)
            => ValueTask.FromResult(GetSession(request));
        ValueTask<AgentSessionContextCheckpointRecord?> IRuntimeCatalogService.GetSessionContextCheckpointAsync(Guid request, CancellationToken token)
            => ValueTask.FromResult(GetLatestSessionContextCheckpoint(request));
        ValueTask<AgentProfileModelBindingRecord?> IRuntimeCatalogService.GetSessionModelBindingAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogGetSessionModelBindingRequest request, CancellationToken token)
            => ValueTask.FromResult(GetSessionModelBinding(request.SessionId, request.CapabilityKind));
        ValueTask<AgentProfileRecord?> IRuntimeCatalogService.GetSessionProfileAsync(Guid request, CancellationToken token)
            => ValueTask.FromResult(GetSessionProfile(request));
        ValueTask<AgentWorkspaceRecord?> IRuntimeCatalogService.GetWorkspaceAsync(string request, CancellationToken token)
            => GetWorkspaceAsync(request, token);
        ValueTask<IReadOnlyList<AgentProfileRecord>> IRuntimeCatalogService.ListProfilesAsync(CancellationToken token)
            => ValueTask.FromResult(ListProfiles());
        ValueTask<IReadOnlyList<AgentSessionRecord>> IRuntimeCatalogService.ListSessionsAsync(CancellationToken token)
            => ValueTask.FromResult(ListSessions());
        ValueTask<IReadOnlyList<AgentSessionRecord>> IRuntimeCatalogService.ListSessionsForProfileAsync(string request, CancellationToken token)
            => ValueTask.FromResult(ListSessionsForProfile(request));
        ValueTask<IReadOnlyList<AgentSessionRecord>> IRuntimeCatalogService.ListSessionsForWorkspaceAsync(string request, CancellationToken token)
            => ValueTask.FromResult(ListSessionsForWorkspace(request));
        ValueTask<IReadOnlyList<AgentWorkspaceRecord>> IRuntimeCatalogService.ListWorkspacesAsync(CancellationToken token)
            => ListWorkspacesAsync(token);
        ValueTask<MemoryModels.AgentTranscriptToolDetailRecord?> IRuntimeCatalogService.GetTranscriptToolDetailAsync(MemoryModels.AgentTranscriptToolDetailRequest request, CancellationToken token)
            => ValueTask.FromResult<MemoryModels.AgentTranscriptToolDetailRecord?>(null);
        ValueTask<MemoryModels.AgentCompactTranscriptPage> IRuntimeCatalogService.ReadCompactTranscriptAsync(MemoryModels.AgentCompactTranscriptRequest request, CancellationToken token)
            => ValueTask.FromException<MemoryModels.AgentCompactTranscriptPage>(new NotSupportedException("Memory indexing does not read Compact transcripts."));
        ValueTask<MemoryModels.AgentTranscriptActivityMembersPage> IRuntimeCatalogService.ReadActivityMembersAsync(MemoryModels.AgentTranscriptActivityMembersRequest request, CancellationToken token)
            => ValueTask.FromException<MemoryModels.AgentTranscriptActivityMembersPage>(new NotSupportedException("Memory indexing does not expand transcript groups."));
        ValueTask<IReadOnlyList<AgentTurnRecord>> IRuntimeCatalogService.ListRecentTranscriptHeadersAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogListRecentTranscriptHeadersRequest request, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyList<AgentTurnRecord>>([]);
        ValueTask<IReadOnlyList<AgentTurnRecord>> IRuntimeCatalogService.ListRecentTurnsAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogListRecentTurnsRequest request, CancellationToken token)
            => ValueTask.FromResult(ListRecentTurns(request.SessionId, checked((int)request.Limit)));
        ValueTask<IReadOnlyList<AgentTurnRecord>> IRuntimeCatalogService.ListTranscriptHeadersAfterAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogListTranscriptHeadersAfterRequest request, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyList<AgentTurnRecord>>([]);
        ValueTask<IReadOnlyList<AgentTurnRecord>> IRuntimeCatalogService.ListTranscriptHeadersBeforeAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogListTranscriptHeadersBeforeRequest request, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyList<AgentTurnRecord>>([]);
        ValueTask<IReadOnlyList<AgentTurnRecord>> IRuntimeCatalogService.ListTurnsAfterAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogListTurnsAfterRequest request, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyList<AgentTurnRecord>>([]);
        ValueTask<IReadOnlyList<AgentTurnRecord>> IRuntimeCatalogService.ListTurnsBeforeAsync(MemoryModels.CYounics_Ai_Agent_Runtime_Catalog_RuntimeCatalogListTurnsBeforeRequest request, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyList<AgentTurnRecord>>([]);
        public TaskCompletionSource Watching { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<MemoryModels.AgentRuntimeCatalogEvent> Events { get; } = Channel.CreateUnbounded<MemoryModels.AgentRuntimeCatalogEvent>();

        IAsyncEnumerable<MemoryModels.AgentRuntimeCatalogEvent> IRuntimeCatalogService.WatchAsync(CancellationToken token)
        {
            Watching.TrySetResult();
            return Events.Reader.ReadAllAsync(token);
        }
    }

    private sealed class TestPackageContext : IPackageContext
    {
        public TestPackageContext(string rootPath)
        {
            Directory.CreateDirectory(rootPath);
            ContentRootPath = rootPath;
            Storage = new TestPackageStorageContext(rootPath);
            MutableSettings = new TestPackageSettings();
        }

        public string PackageId => "test.package.agent.memory.semantic";
        public string Version => "1.0.0";
        public string ContentRootPath { get; }
        public IPackageStorageContext Storage { get; }
        public TestPackageSettings MutableSettings { get; }
        public IPackageSettings Settings => MutableSettings;
        public IPackageSecrets Secrets { get; } = new TestPackageSecrets();
        public IPackageLogging Logging { get; } = NullPackageLogging.Instance;
    }

    private sealed class TestPackageStorageContext : IPackageStorageContext
    {
        public TestPackageStorageContext(string rootPath)
        {
            Directory.CreateDirectory(rootPath);
            Files = new TestPackageFileStore(rootPath);
            RoleLocalWorkspace = new TestPackageRoleLocalWorkspace(rootPath);
        }

        public IPackageFileStore Files { get; }
        public IPackageKeyValueStore State { get; } = new TestPackageKeyValueStore();
        public IPackageRoleLocalWorkspace RoleLocalWorkspace { get; }
    }

    private sealed class TestPackageFileStore(string rootPath) : TestPackageFileStoreBase(rootPath);

    private sealed class TestPackageKeyValueStore : IPackageKeyValueStore
    {
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            return Task.FromResult<string?>(null);
        }
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            TestPackageStorageGuards.Value(value);
            return Task.CompletedTask;
        }
        public Task<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            return Task.FromResult(false);
        }
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<string>> ListKeysAsync(string? prefix = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Prefix(prefix);
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
    }

    private sealed class TestPackageSettings : IPackageSettings
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            return Task.FromResult(_values.GetValueOrDefault(key));
        }

        public Task<string?> GetStoredValueAsync(string key, CancellationToken cancellationToken = default)
            => GetValueAsync(key, cancellationToken);

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            TestPackageStorageGuards.Value(value);
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            _values.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class TestPackageSecrets : InMemoryPackageSecrets;
}
