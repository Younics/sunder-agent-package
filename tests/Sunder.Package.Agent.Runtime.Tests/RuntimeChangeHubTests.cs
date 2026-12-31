extern alias AgentCore;

using AgentCore::Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Xunit;
using AgentRuntimeChangeHub = Sunder.Package.Agent.Runtime.AgentRuntimeChangeHub;
using AgentRuntimeTransportBudgetState = Sunder.Package.Agent.Runtime.AgentRuntimeTransportBudgetState;
using WorkerModels = Sunder.Package.Agent.Contracts.Models;
using WorkerRuntime = Sunder.Package.Agent.Runtime;

namespace Sunder.Package.Agent.Tests;

[Collection("Runtime correctness")]
public sealed class RuntimeChangeHubTests
{
    [Fact]
    public void RuntimeChangeKind_PreservesV1WireValuesAndAppendsMutation()
    {
        Assert.Equal(0, (int)AgentRuntimeChangeKind.Connected);
        Assert.Equal(6, (int)AgentRuntimeChangeKind.Turn);
        Assert.Equal(7, (int)AgentRuntimeChangeKind.TranscriptReset);
        Assert.Equal(8, (int)AgentRuntimeChangeKind.RunActivity);
        Assert.Equal(9, (int)AgentRuntimeChangeKind.Permission);
        Assert.Equal(10, (int)AgentRuntimeChangeKind.TurnMutation);
        Assert.Equal(11, (int)AgentRuntimeChangeKind.ChatPreferences);
    }

    [Fact]
    public async Task ChangeHub_ReplaysAfterRevision()
    {
        using var runtime = ChangeHubRuntime.Create();
        runtime.Workspaces.CreateWorkspace("first");
        var firstRevision = runtime.Hub.Revision;
        var second = runtime.Workspaces.CreateWorkspace("second");

        await using var subscription = runtime.Hub.SubscribeAsync(
            new WorkerRuntime.AgentChangeSubscription(firstRevision)).GetAsyncEnumerator();

        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Workspace, subscription.Current.Kind);
        Assert.Equal(firstRevision + 1, subscription.Current.Revision);
        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Session, subscription.Current.Kind);
        Assert.Equal(firstRevision + 2, subscription.Current.Revision);
        Assert.Equal(second.WorkspaceId, subscription.Current.Session?.Session.WorkspaceId);
        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Connected, subscription.Current.Kind);
    }

    [Fact]
    public async Task ChangeHub_PreservesV1TurnsAndNegotiatesCompactMutations()
    {
        using var runtime = ChangeHubRuntime.Create();
        var workspace = runtime.Workspaces.CreateWorkspace("compatibility");
        var session = runtime.Sessions.CreateSession(
            "compatibility",
            workspaceId: workspace.WorkspaceId);
        var revision = runtime.Hub.Revision;
        await using var legacy = runtime.Hub.SubscribeAsync(
            new WorkerRuntime.AgentChangeSubscription(revision)).GetAsyncEnumerator();
        await using var current = runtime.Hub.SubscribeAsync(
            new WorkerRuntime.AgentChangeSubscription(revision, SupportsTurnMutations: true)).GetAsyncEnumerator();
        Assert.True(await legacy.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Connected, legacy.Current.Kind);
        Assert.True(await current.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Connected, current.Current.Kind);

        var turn = runtime.Sessions.AppendTextTurn(
            session.SessionId,
            WorkerModels.AgentMessageRole.Assistant,
            "stream compatibility");

        Assert.True(await legacy.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Turn, legacy.Current.Kind);
        Assert.Equal(turn.TurnId, legacy.Current.Turn?.TurnId);
        Assert.Equal("stream compatibility", legacy.Current.Turn?.Items.Single().TextContent);
        Assert.Null(legacy.Current.TurnMutation);
        Assert.True(await current.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.TurnMutation, current.Current.Kind);
        Assert.Null(current.Current.Turn);
        Assert.Equal(turn.TurnId, current.Current.TurnMutation?.TurnId);
    }

    [Fact]
    public async Task ChangeHub_LongBacklogRequiresResnapshotAndKeepsTheLiveHandoff()
    {
        using var runtime = ChangeHubRuntime.Create();
        var start = runtime.Hub.Revision;
        for (var index = 0; index < 53; index++) runtime.Hub.NotifyPermissionChanged(null);

        await using var subscription = runtime.Hub.SubscribeAsync(
            new WorkerRuntime.AgentChangeSubscription(start)).GetAsyncEnumerator();

        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.ResnapshotRequired, subscription.Current.Kind);
        Assert.Equal(start + 53, subscription.Current.Revision);
        var preferences = new WorkerRuntime.AgentChatPreferences(runtime.Hub.InstanceId, 1, new(null, null, null), false);
        runtime.Hub.NotifyChatPreferencesChanged(preferences);
        Assert.True(await subscription.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(start + 54, subscription.Current.Revision);
        Assert.Equal(preferences, subscription.Current.Preferences);
    }

    [Fact]
    public async Task ChangeHub_SlowSubscriberIsBoundedAndReset()
    {
        using var runtime = ChangeHubRuntime.Create();
        await using var subscription = runtime.Hub.SubscribeAsync(
            new WorkerRuntime.AgentChangeSubscription(runtime.Hub.Revision)).GetAsyncEnumerator();
        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Connected, subscription.Current.Kind);

        for (var index = 0; index < 80; index++)
        {
            runtime.Workspaces.CreateWorkspace($"slow-{index}");
        }

        WorkerRuntime.AgentRuntimeChange? terminal = null;
        while (await subscription.MoveNextAsync())
        {
            terminal = subscription.Current;
        }

        Assert.NotNull(terminal);
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.ResnapshotRequired, terminal!.Kind);
        Assert.Equal(runtime.Hub.Revision, terminal.Revision);
    }

    [Fact]
    public async Task ChangeHub_FitsLiveAndReplayedEventsForEachSubscriberIndependently()
    {
        var budgets = new AgentRuntimeTransportBudgetState();
        using var runtime = ChangeHubRuntime.Create(budgets);
        var workspace = runtime.Workspaces.CreateWorkspace("shared");
        var session = runtime.Sessions.CreateSession("shared", workspaceId: workspace.WorkspaceId);
        var start = runtime.Hub.Revision;
        var desktop = new WorkerRuntime.AgentChangeSubscription(start, true, 8 * 1024 * 1024);
        var browser = desktop with { EventValueBytes = 128 * 1024 };
        await using var large = runtime.Hub.SubscribeAsync(desktop).GetAsyncEnumerator();
        await using var small = runtime.Hub.SubscribeAsync(browser).GetAsyncEnumerator();
        Assert.True(await large.MoveNextAsync());
        Assert.True(await small.MoveNextAsync());

        var limit = browser.EventValueBytes!.Value;
        _ = budgets.Negotiate(new(limit, limit, limit, 0, true));
        var turn = runtime.Sessions.AppendTextTurn(session.SessionId, WorkerModels.AgentMessageRole.Assistant,
            new string('x', limit));
        await AssertViews(large, small);
        await using var smallReplay = runtime.Hub.SubscribeAsync(browser).GetAsyncEnumerator();
        await using var largeReplay = runtime.Hub.SubscribeAsync(desktop).GetAsyncEnumerator();
        await AssertViews(largeReplay, smallReplay);

        async Task AssertViews(IAsyncEnumerator<WorkerRuntime.AgentRuntimeChange> full,
            IAsyncEnumerator<WorkerRuntime.AgentRuntimeChange> bounded)
        {
            Assert.True(await full.MoveNextAsync());
            Assert.True(await bounded.MoveNextAsync());
            Assert.Equal(turn.TurnId, full.Current.TurnMutation?.TurnId);
            Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.ResnapshotRequired, bounded.Current.Kind);
            Assert.Equal(full.Current.Revision, bounded.Current.Revision);
            Assert.Equal(runtime.Hub.InstanceId, bounded.Current.RuntimeInstanceId);
            Assert.Null(bounded.Current.TurnMutation);
        }
    }

    [Fact]
    public async Task ChangeHub_RejectsAnEventLimitTooSmallForTheResetCursor()
    {
        using var runtime = ChangeHubRuntime.Create();
        await using var events = runtime.Hub.SubscribeAsync(new(0, EventValueBytes: 1)).GetAsyncEnumerator();
        await Assert.ThrowsAsync<WorkerRuntime.AgentOwnerOperationException>(() => events.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task ChangeHub_SlowSubscriberIsByteBoundedAndReset()
    {
        using var runtime = ChangeHubRuntime.Create();
        var workspace = runtime.Workspaces.CreateWorkspace("byte-bounded-subscriber");
        var session = runtime.Sessions.CreateSession(
            "byte-bounded-subscriber",
            workspaceId: workspace.WorkspaceId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new WorkerRuntime.AgentChangeSubscription(runtime.Hub.Revision, SupportsTurnMutations: true);
        await using var desktop = runtime.Hub.SubscribeAsync(request, timeout.Token).GetAsyncEnumerator();
        await using var subscription = runtime.Hub.SubscribeAsync(
            request with { EventValueBytes = 1024 * 1024 }, timeout.Token).GetAsyncEnumerator();
        Assert.True(await desktop.MoveNextAsync());
        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.Connected, subscription.Current.Kind);

        for (var index = 0; index < 3; index++)
        {
            runtime.Sessions.AppendTextTurn(
                session.SessionId,
                WorkerModels.AgentMessageRole.Assistant,
                new string((char)('a' + index), 750_000));
        }

        var deliveredChanges = 0;
        WorkerRuntime.AgentRuntimeChange? terminal = null;
        while (await subscription.MoveNextAsync())
        {
            terminal = subscription.Current;
            if (terminal.Kind == WorkerRuntime.AgentRuntimeChangeKind.TurnMutation)
            {
                deliveredChanges++;
            }
        }

        Assert.Equal(2, deliveredChanges);
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.ResnapshotRequired, terminal?.Kind);
        Assert.Equal(runtime.Hub.Revision, terminal?.Revision);
        var desktopTurns = 0;
        while (desktop.Current.Revision < runtime.Hub.Revision)
        {
            Assert.True(await desktop.MoveNextAsync());
            Assert.NotEqual(WorkerRuntime.AgentRuntimeChangeKind.ResnapshotRequired, desktop.Current.Kind);
            if (desktop.Current.Kind == WorkerRuntime.AgentRuntimeChangeKind.TurnMutation) desktopTurns++;
        }
        Assert.Equal(3, desktopTurns);
        await using var replay = runtime.Hub.SubscribeAsync(
            request with { EventValueBytes = 1024 * 1024 }, timeout.Token).GetAsyncEnumerator();
        Assert.True(await replay.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.ResnapshotRequired, replay.Current.Kind);
        Assert.Equal(runtime.Hub.Revision, replay.Current.Revision);
        await using var desktopReplay = runtime.Hub.SubscribeAsync(request, timeout.Token).GetAsyncEnumerator();
        Assert.True(await desktopReplay.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.TurnMutation, desktopReplay.Current.Kind);
    }

    [Fact]
    public async Task ChangeHub_ReplayIsByteBoundedAndRequiresResnapshot()
    {
        using var rpc = new RegressionTestRpcState();
        const int valueBytes = 1024 * 1024;
        var budgets = new AgentRuntimeTransportBudgetState(new RegressionTestRpcClient(rpc, "younics.ai.agent",
            new Sunder.Sdk.Rpc.SunderRpcResourceProfile(new string('a', 64), valueBytes, 64, 524_288, 4096, 512 * 1024, valueBytes)));
        Assert.Equal(valueBytes, budgets.ForSubscription(int.MaxValue).EventValueBytes);
        Assert.Equal(valueBytes, budgets.ForResponse(int.MaxValue).ResponseValueBytes);
        using var runtime = ChangeHubRuntime.Create(budgets);
        var workspace = runtime.Workspaces.CreateWorkspace("byte-bounded-replay");
        var session = runtime.Sessions.CreateSession(
            "byte-bounded-replay",
            workspaceId: workspace.WorkspaceId);
        var beforeLargeChanges = runtime.Hub.Revision;

        for (var index = 0; index < 6; index++)
        {
            runtime.Sessions.AppendTextTurn(
                session.SessionId,
                WorkerModels.AgentMessageRole.Assistant,
                new string((char)('a' + index), 750_000));
        }

        await using var subscription = runtime.Hub.SubscribeAsync(
            new WorkerRuntime.AgentChangeSubscription(beforeLargeChanges)).GetAsyncEnumerator();

        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(WorkerRuntime.AgentRuntimeChangeKind.ResnapshotRequired, subscription.Current.Kind);
        Assert.Equal(runtime.Hub.Revision, subscription.Current.Revision);
    }

    private sealed class ChangeHubRuntime : IDisposable
    {
        private readonly RegressionTestPackageScope _scope;

        private ChangeHubRuntime(
            RegressionTestPackageScope scope,
            AgentSessionService sessions,
            AgentWorkspaceService workspaces,
            AgentRuntimeChangeHub hub)
        {
            _scope = scope;
            Sessions = sessions;
            Workspaces = workspaces;
            Hub = hub;
        }

        public AgentSessionService Sessions { get; }
        public AgentWorkspaceService Workspaces { get; }
        public AgentRuntimeChangeHub Hub { get; }

        public static ChangeHubRuntime Create(
            AgentRuntimeTransportBudgetState? transportBudgets = null)
        {
            var scope = RegressionTestPackageScope.Create();
            var catalog = new RegressionTestExtensionCatalog();
            var store = new AgentLocalStore(scope.Context);
            var sessions = new AgentSessionService(store, catalog.SessionCleaners);
            var workspaces = new AgentWorkspaceService(store, catalog.SessionCleaners, sessions);
            var executionTargets = new AgentExecutionTargetService(catalog.ExecutionTargets);
            var tools = new AgentToolService(
                sessions,
                workspaces,
                executionTargets,
                catalog.ToolSources,
                catalog.ObservedToolExecutions);
            var profiles = catalog.CreateProfileService(store, tools);
            return new ChangeHubRuntime(
                scope,
                sessions,
                workspaces,
                new AgentRuntimeChangeHub(profiles, workspaces, sessions, transportBudgets));
        }

        public void Dispose()
        {
            Hub.Dispose();
            _scope.Dispose();
        }
    }
}
