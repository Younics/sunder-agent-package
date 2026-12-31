using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.HistorySearch;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class HistorySearchFreshReviewTests
{
    [Fact]
    public async Task CompleteStateAndHitSerialization_RedactsEveryDisplayCanary()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var services = CreateRuntime(scope);
        var workspaces = services.GetRequiredService<AgentWorkspaceService>();
        var profiles = services.GetRequiredService<AgentProfileService>();
        var sessions = services.GetRequiredService<AgentSessionService>();
        var workspace = workspaces.CreateWorkspace("Useful Workspace password=workspace-label-canary");
        var profile = await profiles.CreateProfileAsync("Useful Profile token: profile-label-canary");
        var session = sessions.CreateSession(
            "Useful Session client_secret='session-label-canary'",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        sessions.AppendTextTurn(
            session.SessionId,
            AgentMessageRole.User,
            "serialized-output-anchor authorization: Basic body-output-canary");
        var indexer = services.GetRequiredService<HistorySearchIndexingService>();
        var projection = services.GetRequiredService<HistorySearchStore>();
        var runtimeState = services.GetRequiredService<HistorySearchRuntimeState>();
        var search = services.GetRequiredService<HistorySearchService>();
        await indexer.StartAsync();
        await WaitUntilAsync(() => projection.GetSnapshot().DocumentCount == 1);
        const string providerPackageId = "useful-package-password=provider-e\u0301";
        const string providerId = "useful-provider-token=provider-e\u0301";
        const string modelId = "useful-model-api_key=model-e\u0301";
        var configuration = projection.ChangeConfiguration(
            semanticEnabled: true,
            providerPackageId,
            providerId,
            modelId,
            spaceFingerprint: new string('f', 64));
        services.GetRequiredService<HistorySemanticOperationFence>().Activate(configuration.Revision);
        runtimeState.Publish(status => status with
        {
            FailureCode = "useful-failure-code",
            FailureMessage = "Useful failure secret=status-message-canary",
        });

        var response = await search.SearchAsync(new HistorySearchRequest("serialized-output-anchor"));
        var state = await search.GetStateAsync(new HistorySearchStateRequest(
            IncludeAdvancedFilters: true,
            Limit: HistorySearchLimits.MaximumStateOptions));
        var hit = Assert.Single(response.Results);
        var serialized = JsonSerializer.Serialize(new { Hit = hit, State = state });
        var canaries = new[]
        {
            "workspace-label-canary",
            "profile-label-canary",
            "session-label-canary",
            "body-output-canary",
            "status-message-canary",
        };

        Assert.All(canaries, canary => Assert.DoesNotContain(canary, serialized, StringComparison.Ordinal));
        Assert.Contains("Useful Workspace", hit.WorkspaceName, StringComparison.Ordinal);
        Assert.Contains("Useful Session", hit.SessionTitle, StringComparison.Ordinal);
        Assert.Contains(state.Workspaces, option => option.DisplayName.Contains("Useful Workspace", StringComparison.Ordinal));
        Assert.Contains(state.Profiles, option => option.DisplayName.Contains("Useful Profile", StringComparison.Ordinal));
        Assert.Contains(state.Sessions, option => option.DisplayName.Contains("Useful Session", StringComparison.Ordinal));
        Assert.Contains("Useful failure", state.Status.FailureMessage, StringComparison.Ordinal);
        Assert.Equal(providerPackageId, state.Status.EmbeddingProviderPackageId);
        Assert.Equal(providerId, state.Status.EmbeddingProviderId);
        Assert.Equal(modelId, state.Status.EmbeddingModelId);
        await indexer.StopAsync();
    }

    [Fact]
    public async Task ReplacementOverflow_ReconcilesMoreThan4096PostScanMutationsLosslessly()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var services = CreateRuntime(scope);
        var workspace = services.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Overflow");
        var sessions = services.GetRequiredService<AgentSessionService>();
        var createdSessions = Enumerable.Range(0, 102)
            .Select(index => sessions.CreateSession($"Session {index:D3}", workspaceId: workspace.WorkspaceId))
            .OrderBy(static session => session.SessionId.ToString("D"), StringComparer.Ordinal)
            .ToArray();
        var updateTurn = sessions.AppendTextTurn(
            createdSessions[0].SessionId,
            AgentMessageRole.User,
            "overflowoldmarker");
        sessions.AppendTextTurn(
            createdSessions[1].SessionId,
            AgentMessageRole.User,
            "overflowdeletekeep");
        var rollbackAnchor = sessions.AppendTextTurn(
            createdSessions[1].SessionId,
            AgentMessageRole.User,
            "overflowdeleteanchor");
        sessions.AppendTextTurn(
            createdSessions[1].SessionId,
            AgentMessageRole.Assistant,
            "overflowstaledelete");
        foreach (var session in createdSessions.Skip(2))
        {
            sessions.AppendTextTurn(session.SessionId, AgentMessageRole.User, $"baseline {session.SessionId:N}");
        }

        var indexer = services.GetRequiredService<HistorySearchIndexingService>();
        var projection = services.GetRequiredService<HistorySearchStore>();
        var runtimeState = services.GetRequiredService<HistorySearchRuntimeState>();
        var search = services.GetRequiredService<HistorySearchService>();
        // Keep both WALs open while the replacement generation is paused.
        using var authoritativeConnection = new SqliteConnection(
            $"Data Source={services.GetRequiredService<AgentLocalStore>().DatabasePath};Pooling=False");
        using var projectionConnection = new SqliteConnection($"Data Source={projection.DatabasePath};Pooling=False");
        authoritativeConnection.Open();
        projectionConnection.Open();
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var mutationDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var inserted = 0;
        var phase = "indexing the initial sessions";
        try
        {
            await indexer.StartAsync();
            await WaitUntilAsync(
                () => runtimeState.Current is { Availability: HistorySearchAvailability.Ready, IndexedDocuments: 104 },
                TimeSpan.FromMinutes(2));
            var initial = projection.GetSnapshot();
            Assert.Equal(104, initial.DocumentCount);
            Assert.NotNull(initial.ActiveTextGenerationId);
            indexer.AfterSessionScanAsync = async (completed, token) =>
            {
                if (completed == 2)
                {
                    scanned.TrySetResult();
                    await resume.Task.WaitAsync(token);
                }
            };
            phase = "waiting for two scanned sessions";
            indexer.RequestRebuild();
            await scanned.Task.WaitAsync(mutationDeadline.Token);
            phase = "appending distinct turns";
            // Fill the queue after the scan with 4,096 real committed turns, without
            // paying for thousands of separate WAL flushes on hosted Windows disks.
            var burst = new AgentTurnRecord[4_096];
            var template = Assert.Single(updateTurn.Items);
            using (var transaction = authoritativeConnection.BeginTransaction())
            {
                for (; inserted < burst.Length; inserted++)
                {
                    mutationDeadline.Token.ThrowIfCancellationRequested();
                    var id = Guid.NewGuid();
                    var now = DateTimeOffset.UtcNow;
                    var item = template with { ItemId = id, TurnId = id, TextContent = $"overflowunique{inserted:D4}" };
                    burst[inserted] = AgentLocalStore.InsertTurn(authoritativeConnection, transaction,
                        new AgentTurnRecord(id, updateTurn.SessionId, AgentMessageRole.Assistant, AgentTurnKind.Message,
                            [item], now, now));
                }
                transaction.Commit();
            }
            foreach (var turn in burst)
                sessions.NotifyTurnChanged(turn.SessionId, turn);
            Assert.Equal(4_096, runtimeState.Current.PendingChanges);
            phase = "overflowing the full queue";
            sessions.AppendTextTurn(updateTurn.SessionId, AgentMessageRole.Assistant, "overflowunique4096");
            inserted++;
            Assert.Equal(4_096, runtimeState.Current.PendingChanges);
            Assert.Equal(2, runtimeState.Current.ProgressCompleted);
            phase = "updating and rolling back already-scanned sessions";
            sessions.UpdateTextTurn(updateTurn.TurnId, "overflownewmarker");
            await sessions.RollbackTranscriptAsync(createdSessions[1].SessionId, rollbackAnchor.TurnId, mutationDeadline.Token);
            resume.TrySetResult();

            phase = "reconciling overflow";
            const int expectedDocuments = 4_199;
            // Observe one published status while the writer replaces the projection.
            // Opening readers during the large commit can hit SQLite's busy timeout.
            await WaitUntilAsync(
                () => runtimeState.Current is
                {
                    Availability: HistorySearchAvailability.Ready,
                    TextGeneration: { } generation,
                    IndexedDocuments: expectedDocuments,
                    PendingChanges: 0,
                } && generation != initial.ActiveTextGenerationId,
                TimeSpan.FromMinutes(10));
            var replacement = projection.GetSnapshot();
            Assert.NotNull(replacement.ActiveTextGenerationId);
            Assert.NotEqual(initial.ActiveTextGenerationId, replacement.ActiveTextGenerationId);
            Assert.Equal(expectedDocuments, replacement.DocumentCount);

            Assert.Single((await search.SearchAsync(new HistorySearchRequest("overflowunique4096"))).Results);
            Assert.Single((await search.SearchAsync(new HistorySearchRequest("overflownewmarker"))).Results);
            Assert.Empty((await search.SearchAsync(new HistorySearchRequest("overflowoldmarker"))).Results);
            Assert.Single((await search.SearchAsync(new HistorySearchRequest("overflowdeletekeep"))).Results);
            Assert.Empty((await search.SearchAsync(new HistorySearchRequest("overflowdeleteanchor"))).Results);
            Assert.Empty((await search.SearchAsync(new HistorySearchRequest("overflowstaledelete"))).Results);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            throw new TimeoutException($"History overflow timed out while {phase}; inserted={inserted}, status={runtimeState.Current}.", exception);
        }
        finally
        {
            indexer.AfterSessionScanAsync = null;
            resume.TrySetResult();
            await indexer.StopAsync();
        }
    }

    [Fact]
    public async Task WorkspaceRename_ReindexesStoredHitLabelsImmediately()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var services = CreateRuntime(scope);
        var workspaces = services.GetRequiredService<AgentWorkspaceService>();
        var workspace = workspaces.CreateWorkspace("Workspace Before");
        var sessions = services.GetRequiredService<AgentSessionService>();
        var session = sessions.CreateSession("Rename", workspaceId: workspace.WorkspaceId);
        sessions.AppendTextTurn(session.SessionId, AgentMessageRole.User, "workspace-rename-anchor");
        var indexer = services.GetRequiredService<HistorySearchIndexingService>();
        var projection = services.GetRequiredService<HistorySearchStore>();
        var search = services.GetRequiredService<HistorySearchService>();
        await indexer.StartAsync();
        await WaitUntilAsync(() => projection.GetSnapshot().DocumentCount == 1);
        Assert.Equal(
            "Workspace Before",
            Assert.Single((await search.SearchAsync(new HistorySearchRequest("workspace-rename-anchor"))).Results).WorkspaceName);

        workspaces.SaveWorkspace(workspace.WorkspaceId, "Workspace After", description: null);
        var renamed = await WaitForHitAsync(
            search,
            "workspace-rename-anchor",
            static hit => hit.WorkspaceName == "Workspace After");

        Assert.Equal("Workspace After", renamed.WorkspaceName);
        await indexer.StopAsync();
    }

    [Fact]
    public async Task AdvancedStateContinuation_UsesInsertionHighWaterMarkWhenLateSessionHasOlderTimestamp()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var services = CreateRuntime(scope);
        var workspace = services.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Snapshot");
        var sessions = services.GetRequiredService<AgentSessionService>();
        for (var index = 0; index < 25; index++)
        {
            sessions.CreateSession($"Snapshot {index:D2}", workspaceId: workspace.WorkspaceId);
        }
        var search = services.GetRequiredService<HistorySearchService>();
        var first = await search.GetStateAsync(new HistorySearchStateRequest(
            Limit: 10,
            IncludeAdvancedFilters: true));
        Assert.NotNull(first.Continuation);
        var late = sessions.CreateSession("Late session", workspaceId: workspace.WorkspaceId);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                   $"Data Source={services.GetRequiredService<Sunder.Package.Agent.Storage.AgentLocalStore>().DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE AgentSessions
                SET CreatedAtUtc = (SELECT MIN(CreatedAtUtc) FROM AgentSessions)
                WHERE SessionId = $sessionId;
                """;
            command.Parameters.AddWithValue("$sessionId", late.SessionId.ToString("D"));
            command.ExecuteNonQuery();
        }

        var snapshottedIds = await ReadAllStateSessionIdsAsync(search, first, limit: 10);
        var fresh = await search.GetStateAsync(new HistorySearchStateRequest(
            Limit: 10,
            IncludeAdvancedFilters: true));
        var freshIds = await ReadAllStateSessionIdsAsync(search, fresh, limit: 10);

        Assert.DoesNotContain(late.SessionId.ToString("D"), snapshottedIds);
        Assert.Contains(late.SessionId.ToString("D"), freshIds);
    }

    private static RegressionTestRuntime CreateRuntime(RegressionTestPackageScope scope)
        => RegressionTestRuntime.Create(scope.Context);

    private static async Task<IReadOnlySet<string>> ReadAllStateSessionIdsAsync(
        HistorySearchService search,
        HistorySearchState first,
        int limit)
    {
        var ids = first.Sessions.Select(static option => option.Id).ToHashSet(StringComparer.Ordinal);
        var continuation = first.Continuation;
        var pages = 1;
        while (continuation is not null)
        {
            Assert.True(pages++ < HistorySearchLimits.MaximumAdvancedFilterPages);
            var page = await search.GetStateAsync(new HistorySearchStateRequest(
                Continuation: continuation,
                Limit: limit,
                IncludeAdvancedFilters: true));
            ids.UnionWith(page.Sessions.Select(static option => option.Id));
            continuation = page.Continuation;
        }
        return ids;
    }

    private static async Task<HistorySearchHit> WaitForHitAsync(
        HistorySearchService search,
        string query,
        Func<HistorySearchHit, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (true)
        {
            var hit = (await search.SearchAsync(new HistorySearchRequest(query))).Results.SingleOrDefault();
            if (hit is not null && predicate(hit))
            {
                return hit;
            }
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for a refreshed History Search hit.");
            }
            await Task.Delay(20);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(20));
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for History Search state.");
            }
            await Task.Delay(20);
        }
    }
}
