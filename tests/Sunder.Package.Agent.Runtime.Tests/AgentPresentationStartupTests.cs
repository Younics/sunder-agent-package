extern alias AgentCore;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AgentCore::Sunder.Package.Agent.Contracts.Models;
using AgentCore::Sunder.Package.Agent.PackageViews;
using AgentCore::Sunder.Package.Agent.Runtime;
using Xunit;
using AgentChatSelectionStateService = AgentCore::Sunder.Package.Agent.Services.AgentChatSelectionStateService;
using IPresentationDispatcher = AgentCore::Sunder.Package.Agent.Shared.Presentation.IPresentationDispatcher;

namespace Sunder.Package.Agent.Tests;

[Collection("Runtime correctness")]
public sealed class AgentPresentationStartupTests
{
    [Fact]
    public async Task InitializationSharesReplayAndReadsOneDashboardAfterTheLastWorkspaceChange()
    {
        var client = new StartupClient();
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: new(client));
        using var stop = new CancellationTokenSource();
        var waiting = gateway.InitializeAsync(stop.Token);
        await client.Replaying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var continuing = gateway.InitializeAsync();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, client.DashboardReads);
        Assert.False(continuing.IsCompleted);

        client.FinishReplay.SetResult();
        await continuing.WaitAsync(TimeSpan.FromSeconds(5));
        await gateway.InitializeAsync();
        Assert.Equal(1, client.Subscriptions);
        Assert.Equal(1, client.DashboardReads);
        Assert.Equal(1, client.PreferenceReads);
        Assert.Equal("first", gateway.Chat?.CurrentSelection?.WorkspaceId);
    }

    [Fact]
    public async Task InitializationIgnoresSelectionFromAnotherRuntime()
    {
        var client = new StartupClient();
        var selection = new AgentChatSelectionStateService(client);
        selection.Observe(new("previous", 100, new(null, "old", null), true));
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        client.FinishReplay.SetResult();

        await gateway.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("first", selection.CurrentSelection?.WorkspaceId);
        Assert.Equal(1, client.PreferenceReads);
    }

    [Fact]
    public async Task TimeoutDuringReplayReadsCurrentPreferencesInsteadOfAnEarlierEvent()
    {
        var client = new StartupClient { ReplayOldSelection = true };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        var initializing = gateway.InitializeAsync();
        await client.Replaying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("old", selection.CurrentSelection?.WorkspaceId);
        Assert.Null(gateway.ObservedRuntimeFor(selection));

        await initializing.WaitAsync(TimeSpan.FromSeconds(6));

        Assert.Equal("first", selection.CurrentSelection?.WorkspaceId);
        Assert.Equal(1, client.PreferenceReads);
        Assert.Equal(1, client.Subscriptions);
        Assert.Null(gateway.ObservedRuntimeFor(selection));
    }

    [Fact]
    public async Task LateEmptySubscriptionRefreshesUnobservedStateBeforePublishingConnected()
    {
        var client = new StartupClient { DelaySubscription = true };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        var connected = new TaskCompletionSource<(string?, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.ConnectionStateChanged += state =>
        {
            if (state == AgentRuntimeConnectionState.Connected)
                connected.TrySetResult((selection.CurrentSelection?.WorkspaceId, client.DashboardReads));
        };
        await gateway.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal("first", selection.CurrentSelection?.WorkspaceId);
        Assert.Equal(1, client.DashboardReads);
        Assert.False(connected.Task.IsCompleted);

        client.FinishReplay.SetResult();
        Assert.Equal(("replacement", 2), await connected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, client.PreferenceReads);
        Assert.Equal(1, client.Subscriptions);
        Assert.Equal("new", gateway.ObservedRuntimeFor(selection));
        Assert.Null(gateway.ObservedRuntimeFor(new(client)));
    }

    [Fact]
    public async Task LateSettingsConnectionRefreshesTheReplacementOnce()
    {
        var client = new StartupClient { DelaySubscription = true };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        using var view = new AgentPermissionsViewModel(gateway, new InlineDispatcher(), selection: selection);
        var navigation = view.PrepareNavigationAsync(new("settings:younics.ai.agent", new Dictionary<string, string?>()));
        Assert.True(await navigation.AsTask().WaitAsync(TimeSpan.FromSeconds(6)));
        Assert.True(view.CanEdit, view.StatusText);
        Assert.True(view.IsUnrestrictedModeEnabled);
        Assert.Equal(1, client.PreferenceReads);
        Assert.Equal(1, client.PermissionReads);
        view.IsSendOnEnterEnabled = true;

        client.FinishReplay.SetResult();
        await client.ChangeDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("new", gateway.ObservedRuntimeFor(selection));
        Assert.Equal("replacement", selection.CurrentSelection?.WorkspaceId);
        Assert.True(view.IsSendOnEnterEnabled);
        Assert.False(view.IsUnrestrictedModeEnabled);
        Assert.Equal(2, client.PreferenceReads);
        Assert.Equal(2, client.PermissionReads);
        Assert.Equal(0, client.DashboardReads);
    }

    [Fact]
    public async Task QueuedPreferenceReadRechecksTheSubscriptionAfterAnEarlierRead()
    {
        var client = new StartupClient { PauseFirstPreferenceRead = true };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        client.FinishReplay.SetResult();
        await gateway.StartObservationAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("owner", gateway.ObservedRuntimeFor(selection));

        var earlier = selection.LoadPreferencesAsync(default);
        await client.PreferenceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = selection.LoadPreferencesAsync(default, gateway);
        Assert.False(queued.IsCompleted);
        await gateway.DisposeAsync();
        client.ReleasePreference.SetResult();
        await Task.WhenAll(earlier, queued).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, client.PreferenceReads);
        Assert.Equal("changed", selection.CurrentSelection?.WorkspaceId);
    }

    [Fact]
    public async Task DisposalReleasesReplayWaitersWithoutStartingReads()
    {
        var client = new StartupClient();
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: new(client));
        var waiting = gateway.InitializeAsync();
        await client.Replaying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await gateway.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting);
        Assert.Equal(0, client.DashboardReads);
        Assert.Equal(0, client.PreferenceReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfilesReadTheObservedWorkspaceAndKeepChangesDuringTheFirstList(bool changeDuringList)
    {
        var client = new StartupClient { PauseList = changeDuringList };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection, workspaceProfiles: client);
        using var view = new AgentProfilesViewModel(gateway, gateway, selection: selection);
        var initializing = view.InitializeAsync();
        await client.Replaying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.FinishReplay.SetResult();
        if (changeDuringList)
        {
            await client.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.ChangeDuringList.SetResult();
            await client.ChangeDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.ReleaseList.SetResult();
        }
        await initializing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(changeDuringList ? "second" : "first", view.WorkspaceWarning);
        Assert.Equal(changeDuringList, view.CanCreateHere);
        Assert.Equal(changeDuringList ? ["first", "second"] : new[] { "first" }, client.Workspaces.ToArray());
        Assert.Equal(1, client.PreferenceReads);
        Assert.Equal(1, client.DashboardReads);
        Assert.Equal(0, client.CatalogReads);
        await gateway.ListInstalledLocalToolsAsync();
        Assert.Equal(1, client.CatalogReads);
    }

    [Fact]
    public async Task ProfileChangeDuringTheFirstListRefreshesTheDashboard()
    {
        var client = new StartupClient { PauseList = true, ChangeProfile = true };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection, workspaceProfiles: client);
        using var view = new AgentProfilesViewModel(gateway, gateway, selection: selection);
        var initializing = view.InitializeAsync();
        client.FinishReplay.SetResult();
        await client.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.ChangeDuringList.SetResult();
        await client.ChangeDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.ReleaseList.SetResult();

        await initializing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("first", view.WorkspaceWarning);
        Assert.Equal(["first", "first"], client.Workspaces.ToArray());
        Assert.Equal(2, client.DashboardReads);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(50)]
    public async Task SettingsReadPreferencesAndPermissionsOnceWithoutLoadingProfiles(int? resetRevision)
    {
        var client = new StartupClient { ResetRevision = resetRevision };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        using var view = new AgentPermissionsViewModel(gateway, new InlineDispatcher(), selection: selection);
        Assert.Equal(0, client.Subscriptions);
        var navigation = view.PrepareNavigationAsync(new("settings:younics.ai.agent", new Dictionary<string, string?>())).AsTask();
        await client.Replaying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (resetRevision is null or 1)
        {
            Assert.Equal(0, client.PermissionReads);
            client.FinishReplay.SetResult();
        }
        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(resetRevision == 50 ? 1 : 5)));
        Assert.True(view.CanEdit, view.StatusText);
        Assert.False(view.IsSendOnEnterEnabled);
        Assert.Equal(0, client.DashboardReads);
        Assert.Equal(1, client.PreferenceReads);
        Assert.Equal(1, client.PermissionReads);
    }

    [Fact]
    public async Task SettingsObservePermissionChangesWhileTheFirstReadIsPending()
    {
        var client = new StartupClient { PausePermissionRead = true };
        var selection = new AgentChatSelectionStateService(client);
        await using var gateway = new AgentAppRuntimeGateway(client, selectionState: selection);
        using var view = new AgentPermissionsViewModel(gateway, new InlineDispatcher(), selection: selection);
        var editable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(view.CanEdit) && view.CanEdit) editable.TrySetResult();
        };
        client.FinishReplay.SetResult();
        Assert.Equal(0, client.Subscriptions);
        var navigation = view.PrepareNavigationAsync(new("settings:younics.ai.agent", new Dictionary<string, string?>())).AsTask();
        await client.PermissionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await editable.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(view.IsUnrestrictedModeEnabled);

        client.ReleasePermission.SetResult();
        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(view.IsUnrestrictedModeEnabled);
        Assert.Equal(0, client.DashboardReads);
        Assert.Equal(1, client.Subscriptions);
        Assert.Equal(1, client.PreferenceReads);
    }

    private sealed class InlineDispatcher : IPresentationDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class StartupClient : OwnerServiceStub
    {
        public int DashboardReads, CatalogReads, PreferenceReads, PermissionReads, Subscriptions;
        private AgentChatPreferences _preferences = new("owner", 0, new(null, "first", null), false);
        public int? ResetRevision { get; init; }
        public bool DelaySubscription { get; init; }
        public bool ReplayOldSelection { get; init; }
        public bool PauseFirstPreferenceRead { get; init; }
        public bool PausePermissionRead { get; init; }
        public bool PauseList { get; init; }
        public bool ChangeProfile { get; init; }
        public ConcurrentQueue<string> Workspaces { get; } = new();
        public TaskCompletionSource Replaying { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishReplay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ListStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseList { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PreferenceStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePreference { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PermissionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePermission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ChangeDuringList { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ChangeDelivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<WorkspaceProfileList> ListWorkspaceProfilesAsync(string workspaceId, CancellationToken token)
        {
            Workspaces.Enqueue(workspaceId);
            if (PauseList && ListStarted.TrySetResult()) await ReleaseList.Task.WaitAsync(token);
            return new(workspaceId == "second", [], workspaceId);
        }

        public override async ValueTask<TResponse> RespondAsync<TRequest, TResponse>(
            TRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object result;
            switch (request)
            {
                case AgentDashboardRequest:
                    Interlocked.Increment(ref DashboardReads);
                    result = new AgentDashboardProjection(3, [], [], []);
                    break;
                case AgentChatPreferencesRequest:
                    result = _preferences;
                    if (Interlocked.Increment(ref PreferenceReads) == 1 && PauseFirstPreferenceRead)
                    {
                        PreferenceStarted.SetResult();
                        await ReleasePreference.Task.WaitAsync(cancellationToken);
                        _preferences = new("owner", 1, new(null, "changed", null), false);
                    }
                    break;
                case AgentPermissionCommand:
                    var initial = Interlocked.Increment(ref PermissionReads) == 1;
                    if (initial && PausePermissionRead)
                    {
                        PermissionStarted.SetResult();
                        await ReleasePermission.Task.WaitAsync(cancellationToken);
                    }
                    var revision = DelaySubscription && !initial ? 0 : Math.Max(ResetRevision ?? 0, initial ? 3 : 4);
                    result = new AgentPermissionProjection(revision,
                        new(Guid.Empty, initial), [], [], []);
                    break;
                case AgentCatalogRequest:
                    Interlocked.Increment(ref CatalogReads);
                    result = RuntimeSnapshotFixture.CreateProfileDashboardFixture(3).Catalog;
                    break;
                default:
                    throw new NotSupportedException(typeof(TRequest).Name);
            }
            return (TResponse)result;
        }

        public override async IAsyncEnumerable<TEvent> ObserveAsync<TRequest, TEvent>(
            TRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Subscriptions);
            if (DelaySubscription)
            {
                await FinishReplay.Task.WaitAsync(cancellationToken);
                _preferences = new("new", 0, new(null, "replacement", null), false);
                yield return (TEvent)(object)new AgentRuntimeChange(0, AgentRuntimeChangeKind.Connected, RuntimeInstanceId: "new");
                ChangeDelivered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                yield break;
            }
            if (ReplayOldSelection)
            {
                var old = _preferences with { Selection = new(null, "old", null) };
                _preferences = _preferences with { Revision = 1 };
                yield return Change(1, AgentRuntimeChangeKind.ChatPreferences, old);
            }
            else
            {
                yield return ResetRevision is { } reset
                    ? Change(reset, AgentRuntimeChangeKind.ResnapshotRequired)
                    : Change(1, AgentRuntimeChangeKind.Workspace);
            }
            Replaying.TrySetResult();
            await FinishReplay.Task.WaitAsync(cancellationToken);
            yield return Change(2, AgentRuntimeChangeKind.Permission);
            yield return Change(3, AgentRuntimeChangeKind.Profile);
            yield return Change(3, AgentRuntimeChangeKind.Connected);
            if (PausePermissionRead)
            {
                await PermissionStarted.Task.WaitAsync(cancellationToken);
                yield return Change(4, AgentRuntimeChangeKind.Permission);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                yield break;
            }
            await ChangeDuringList.Task.WaitAsync(cancellationToken);
            if (ChangeProfile)
            {
                yield return Change(4, AgentRuntimeChangeKind.Profile);
            }
            else
            {
                _preferences = new("owner", 1, new(null, "second", null), false);
                yield return Change(4, AgentRuntimeChangeKind.ChatPreferences, _preferences);
            }
            ChangeDelivered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            static TEvent Change(long revision, AgentRuntimeChangeKind kind, AgentChatPreferences? preferences = null)
                => (TEvent)(object)new AgentRuntimeChange(revision, kind, RuntimeInstanceId: "owner", Preferences: preferences);
        }
    }
}
