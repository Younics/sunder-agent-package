extern alias AgentCore;

using System.Runtime.CompilerServices;
using AgentCore::Sunder.Package.Agent.Contracts.Models;
using AgentCore::Sunder.Package.Agent.PackageViews;
using AgentCore::Sunder.Package.Agent.Runtime;
using Xunit;
using AgentChatSelectionStateService = AgentCore::Sunder.Package.Agent.Services.AgentChatSelectionStateService;
using AgentPresentationDispatcher = AgentCore::Sunder.Package.Agent.Shared.Presentation.IPresentationDispatcher;
using static Sunder.Package.Agent.Tests.RuntimeSnapshotFixture;

namespace Sunder.Package.Agent.Tests;

[Collection("Runtime correctness")]
public sealed class PermissionStartupObservationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionsViewModel_StartsRuntimeObservation(bool reset)
    {
        var client = new PermissionRuntimeClient(reset);
        var selection = new AgentChatSelectionStateService(client);
        using var dispatcher = new PermissionPresentationDispatcher();
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        AgentPermissionsViewModel? viewModel = null;
        var populated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // With no Avalonia application, the default dispatcher executes inline.
            // Initialization and Connected can reload concurrently; model the actual
            // serialized UI boundary for both publication and collection assertions.
            Task? navigation = null;
            await dispatcher.InvokeAsync(() =>
            {
                viewModel = new AgentPermissionsViewModel(gateway, dispatcher, selection: selection);
                viewModel.Rows.CollectionChanged += (_, _) => ObserveRows();
                viewModel.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(viewModel.IsSendOnEnterEnabled) && !viewModel.IsSendOnEnterEnabled)
                        changed.TrySetResult(Environment.CurrentManagedThreadId);
                };
                Assert.Equal(0, client.SubscriptionCount);
                navigation = viewModel.PrepareNavigationAsync(new("settings:younics.ai.agent.permissions",
                    new Dictionary<string, string?>())).AsTask();
            });
            await WaitUntilAsync(() => client.SubscriptionCount > 0 && gateway.IsRuntimeAvailable);
            await navigation!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(dispatcher.ThreadId, await populated.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await client.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dispatcher.InvokeAsync(() =>
            {
                Assert.Single(viewModel!.Rows);
                Assert.Equal("test.mutate", viewModel.Rows[0].ActionId);
                Assert.True(viewModel.IsSendOnEnterEnabled);
                viewModel.IsUnrestrictedModeEnabled = false;
                viewModel.Rows[0].SelectedDecision = AgentPermissionDecision.Deny;
            });
            client.ChangeEnter.SetResult();
            Assert.Equal(dispatcher.ThreadId, await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            if (reset) await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task? save = null;
            await dispatcher.InvokeAsync(() =>
            {
                Assert.False(viewModel!.IsSendOnEnterEnabled);
                Assert.False(viewModel.IsUnrestrictedModeEnabled);
                Assert.Equal(AgentPermissionDecision.Deny, Assert.Single(viewModel.Rows).SelectedDecision);
                // The owner changes again just before Save, ahead of replay.
                // Saving an untouched checkbox must leave the new value alone.
                viewModel.IsUnrestrictedModeEnabled = true;
                client.ChangeBeforeReplay();
                save = viewModel.SaveCommand.ExecuteAsync(null);
            });
            await save!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, client.PreferenceWrites);
            await dispatcher.InvokeAsync(() => Assert.True(viewModel!.IsSendOnEnterEnabled));
        }
        finally
        {
            if (viewModel is not null) await dispatcher.InvokeAsync(viewModel.Dispose);
        }

        void ObserveRows()
        {
            if (viewModel!.Rows.Count > 0) populated.TrySetResult(Environment.CurrentManagedThreadId);
            if (viewModel.Rows.SingleOrDefault()?.ActionDisplayName == "Updated") refreshed.TrySetResult();
        }
    }

    private sealed class PermissionPresentationDispatcher : AgentPresentationDispatcher, IDisposable
    {
        private readonly DedicatedThreadDispatcher _dispatcher = new("Permission observation test dispatcher");
        public int ThreadId => _dispatcher.ThreadId;
        public bool CheckAccess() => _dispatcher.CheckAccess();
        public Task InvokeAsync(Action action) => _dispatcher.InvokeAsync(action);
        public void Dispose() => _dispatcher.Dispose();
    }

    private sealed class PermissionRuntimeClient(bool reset) : OwnerServiceStub
    {
        private int _subscriptionCount;

        public bool IsAvailable => true;

        public int SubscriptionCount => Volatile.Read(ref _subscriptionCount);
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ChangeEnter { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private AgentChatPreferences _preferences = new("one", 0, new(null, null, null), true);
        public int PreferenceWrites { get; private set; }
        public void ChangeBeforeReplay() => _preferences = _preferences with { Revision = 2, SendOnEnter = true };

        public override ValueTask<TResponse> RespondAsync<TRequest, TResponse>(
            TRequest request,
            CancellationToken cancellationToken = default)
            where TRequest : class
            where TResponse : class
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request is AgentChatPreferencesRequest)
                return ValueTask.FromResult((TResponse)(object)_preferences);
            if (request is AgentChatPreferencesUpdate) PreferenceWrites++;
            if (request is AgentDashboardRequest)
            {
                return ValueTask.FromResult((TResponse)(object)new AgentDashboardProjection(0, [], [], []));
            }
            if (request is AgentPermissionCommand)
            {
                return ValueTask.FromResult((TResponse)(object)new AgentPermissionProjection(
                    _preferences.Revision == 0 ? 0 : 53,
                    SessionState: null,
                    [new AgentPermissionActionDescriptor(
                        "test.mutate",
                        _preferences.Revision == 0 ? "Mutate test state" : "Updated",
                        "Mutates deterministic test state.",
                        [new AgentPermissionBoundaryDescriptor(
                            "test-boundary",
                            "Test boundary",
                            "Requires approval.",
                            AgentPermissionDecision.Ask)])],
                    Overrides: [],
                    PendingRequests: []));
            }

            return ValueTask.FromException<TResponse>(new NotSupportedException(typeof(TRequest).Name));
        }

        public override async IAsyncEnumerable<TEvent> ObserveAsync<TRequest, TEvent>(
            TRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
            where TRequest : class
            where TEvent : class
        {
            Interlocked.Increment(ref _subscriptionCount);
            yield return (TEvent)(object)new AgentRuntimeChange(0, AgentRuntimeChangeKind.Connected, RuntimeInstanceId: "one");
            Connected.TrySetResult();
            await ChangeEnter.Task.WaitAsync(cancellationToken);
            _preferences = _preferences with { Revision = 1, SendOnEnter = false };
            yield return (TEvent)(object)(reset
                ? new AgentRuntimeChange(53, AgentRuntimeChangeKind.ResnapshotRequired, RuntimeInstanceId: "one")
                : new AgentRuntimeChange(1, AgentRuntimeChangeKind.ChatPreferences,
                    RuntimeInstanceId: "one", Preferences: _preferences));
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
