extern alias AgentCore;

using AgentCore::Sunder.Package.Agent.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Storage;
using Xunit;
using AgentChatSelectionStateService = AgentCore::Sunder.Package.Agent.Services.AgentChatSelectionStateService;
using AgentAppServices = AgentCore::Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using AppViews = AgentCore::Sunder.Package.Agent.PackageViews;
using AppModels = AgentCore::Sunder.Package.Agent.Contracts.Models;
using WorkerModels = Sunder.Package.Agent.Contracts.Models;
using WorkerRuntime = Sunder.Package.Agent.Runtime;

namespace Sunder.Package.Agent.Tests;

[Collection("Runtime correctness")]
public sealed class ChatSelectionStateTests
{
    [Fact]
    public async Task PairedWorkspaceChangesRefreshTheCatalogAndDoNotCarryAnAgentIntoAnotherWorkspace()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        await using var runtime = RegressionTestRuntime.Create(scope.Context, extensions);
        var first = Assert.Single(runtime.GetRequiredService<AgentLocalStore>().ListWorkspaces());
        var workspaces = runtime.GetRequiredService<AgentWorkspaceService>();
        var second = workspaces.CreateWorkspace("Other").WorkspaceId;
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "checkout")).FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        workspaces.SaveWorkspaceAggregate(second, "Other", null,
            [new("checkout", second, root, true, 0, default, default)], [], null);
        await scope.Context.Storage.State.SetValueAsync(WorkerModels.WorkspaceProfileId.SelectionKey, first.WorkspaceId);
        var catalog = runtime.GetRequiredService<AgentRuntimeCatalog>();
        const string selected = WorkerModels.AgentDelegationProtocol.SelectedWorkspace;
        Assert.Equal(first.WorkspaceId, (await catalog.GetWorkspaceAsync(selected))?.WorkspaceId);

        var owner = extensions.AddOwnerRuntimeProvider(runtime.GetRequiredService<WorkerRuntime.AgentOwnerRuntimeProvider>());
        var selection = new AgentChatSelectionStateService(owner);
        var profiles = AgentRoleBoundary.As<AgentAppServices.IAgentProfileService>(runtime.GetRequiredService<AgentProfileService>());
        var resources = new AgentOwnerResources(extensions.GetServiceProviders<AgentAppServices.IAgentRuntimeService>(),
            extensions.RpcForCaller("younics.ai.agent"));
        await using var gateway = new AgentAppRuntimeGateway(owner, resources, selectionState: selection, workspaceProfiles: profiles);
        AgentAppServices.IAgentProfileService paired = gateway;
        var created = await paired.CreateWorkspaceProfileAsync(second, default);
        var listed = Assert.Single((await paired.ListWorkspaceProfilesAsync(second, default)).Profiles);
        Assert.Equal(created.ProfileId, listed.ProfileId);
        Assert.Equal(created.UpdatedAtUtc, listed.UpdatedAtUtc);
        var edit = AppModels.WorkspaceProfileId.ForEdit(created);
        await gateway.SaveProfileAsync(edit, "Paired agent", null, "Use this workspace", null, null, null, null);
        var updated = Assert.Single((await paired.ListWorkspaceProfilesAsync(second, default)).Profiles);
        Assert.Equal(created.ProfileId, updated.ProfileId);
        Assert.Equal("Paired agent", updated.DisplayName);
        Assert.NotEqual(edit, AppModels.WorkspaceProfileId.ForEdit(updated));
        var initial = await owner.GetChatPreferencesAsync(new(), default);
        Assert.Equal(first.WorkspaceId, initial.Selection.WorkspaceId);
        await Assert.ThrowsAsync<SunderRpcException>(async () => await owner.UpdateChatPreferencesAsync(
            new(initial.RuntimeInstanceId, initial.Revision, new(created.ProfileId, first.WorkspaceId, null)), default));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var updates = catalog.WatchAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        Assert.IsType<WorkerModels.AgentRuntimeCatalogResetEvent>(updates.Current);
        var saved = await owner.UpdateChatPreferencesAsync(
            new(initial.RuntimeInstanceId, initial.Revision, new(created.ProfileId, second, null)), default);
        Assert.True(await updates.MoveNextAsync());
        Assert.IsType<WorkerModels.AgentRuntimeCatalogResetEvent>(updates.Current);
        Assert.Equal(second, (await catalog.GetWorkspaceAsync(selected))?.WorkspaceId);
        Assert.Null((await owner.GetChatPreferencesAsync(new(first.WorkspaceId), default)).Selection.ProfileId);
        Assert.Equal(saved, await owner.GetChatPreferencesAsync(new(), default));
        await paired.InvalidateWorkspaceSelectionAsync(default);
        Assert.True(await updates.MoveNextAsync());
        Assert.IsType<WorkerModels.AgentRuntimeCatalogResetEvent>(updates.Current);
        Assert.True(await updates.MoveNextAsync());
        Assert.Equal(string.Empty, Assert.IsType<WorkerModels.AgentProfileCatalogEvent>(updates.Current).ProfileId);
        Assert.Equal(saved, await owner.GetChatPreferencesAsync(new(), default));
        await selection.SaveSelectedWorkspaceIdAsync(null);
        Assert.True(await updates.MoveNextAsync());
        Assert.IsType<WorkerModels.AgentRuntimeCatalogResetEvent>(updates.Current);
        Assert.Null(await selection.GetSelectedProfileIdAsync());
        Assert.Null(await catalog.GetWorkspaceAsync(selected));
        Assert.Equal(first.WorkspaceId, await scope.Context.Storage.State.GetValueAsync(WorkerModels.WorkspaceProfileId.SelectionKey));
        await gateway.DeleteProfileAsync(AppModels.WorkspaceProfileId.ForEdit(updated));
        Assert.Empty((await paired.ListWorkspaceProfilesAsync(second, default)).Profiles);
    }

    [Fact]
    public async Task NarrowSideListsFollowChatWithoutOpeningEditorsOrReplacingAnUnsavedDraft()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var catalog = new RegressionTestExtensionCatalog();
        await using var runtime = RegressionTestRuntime.Create(scope.Context, catalog);
        var store = runtime.GetRequiredService<AgentLocalStore>();
        var first = Assert.Single(store.ListWorkspaces());
        var profile = Assert.Single(store.ListProfiles());
        var other = runtime.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Other");
        var profiles = runtime.GetRequiredService<AgentProfileService>();
        var second = await profiles.CreateProfileAsync("Second");
        var owner = catalog.AddOwnerRuntimeProvider(runtime.GetRequiredService<WorkerRuntime.AgentOwnerRuntimeProvider>());
        var original = await owner.GetChatPreferencesAsync(new(), default);
        var selected = await owner.UpdateChatPreferencesAsync(
            new(original.RuntimeInstanceId, original.Revision, new(profile.ProfileId, first.WorkspaceId, null)), default);
        var resources = new AgentOwnerResources(catalog.GetServiceProviders<AgentAppServices.IAgentRuntimeService>(),
            catalog.RpcForCaller("younics.ai.agent"));
        await using var gateway = new AgentAppRuntimeGateway(owner, resources, selectionState: new(owner));
        await gateway.InitializeAsync();
        await RuntimeSnapshotFixture.WaitUntilAsync(() => gateway.IsRuntimeAvailable);
        using var left = new AppViews.AgentWorkspacesViewModel(gateway, gateway, catalog.WorkspaceEditors) { IsCompactLayout = true };
        using var right = new AppViews.AgentProfilesViewModel(AgentRoleBoundary.As<AgentAppServices.IAgentProfileService>(profiles),
            gateway) { IsCompactLayout = true };
        await left.InitializeAsync();
        await right.InitializeAsync();
        Assert.Equal(first.WorkspaceId, left.ChatWorkspaceId);
        Assert.Equal(profile.ProfileId, right.ChatProfileId);
        Assert.True(left.ShowCompactList && right.IsListActive);
        left.ActivateWorkspace(left.Workspaces.Single(w => w.WorkspaceId == first.WorkspaceId));
        left.DisplayName = "Unsaved edit";
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        right.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(right.ChatProfileId) && right.ChatProfileId == second.ProfileId)
                changed.TrySetResult();
        };
        await owner.UpdateChatPreferencesAsync(
            new(selected.RuntimeInstanceId, selected.Revision, new(second.ProfileId, other.WorkspaceId, null)), default);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(other.WorkspaceId, left.ChatWorkspaceId);
        Assert.Equal(first.WorkspaceId, left.SelectedWorkspace?.WorkspaceId);
        Assert.Equal("Unsaved edit", left.DisplayName);
        Assert.True(right.IsListActive);
        right.IsCompactLayout = false;
        Assert.Null(right.ChatProfileId);
    }

    [Fact]
    public async Task HistoryWithoutChat_FollowsTheCurrentWorkspaceAcrossAReplayGapAndLiveChanges()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var catalog = new RegressionTestExtensionCatalog();
        await using var runtime = RegressionTestRuntime.Create(scope.Context, catalog);
        var first = Assert.Single(runtime.GetRequiredService<AgentLocalStore>().ListWorkspaces());
        var second = runtime.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Other");
        var owner = catalog.AddOwnerRuntimeProvider(runtime.GetRequiredService<WorkerRuntime.AgentOwnerRuntimeProvider>());
        var before = await owner.GetChatPreferencesAsync(new(), default);
        var selected = await owner.UpdateChatPreferencesAsync(
            new(before.RuntimeInstanceId, before.Revision, new(null, first.WorkspaceId, null)), default);
        var hub = runtime.GetRequiredService<WorkerRuntime.AgentRuntimeChangeHub>();
        for (var i = 0; i < 53; i++) hub.NotifyPermissionChanged(null);

        var preferences = new AgentChatSelectionStateService(owner);
        var resources = new AgentOwnerResources(catalog.GetServiceProviders<AgentAppServices.IAgentRuntimeService>(),
            catalog.RpcForCaller("younics.ai.agent"));
        await using var gateway = new AgentAppRuntimeGateway(owner, resources, selectionState: preferences);
        var changes = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        preferences.SelectedWorkspaceChanged += changes.Enqueue;
        gateway.StartObservingHistoryStatus();
        await RuntimeSnapshotFixture.WaitUntilAsync(() => changes.Count > 0);
        await owner.UpdateChatPreferencesAsync(
            new(selected.RuntimeInstanceId, selected.Revision, new(null, second.WorkspaceId, null)), default);
        await RuntimeSnapshotFixture.WaitUntilAsync(() => changes.Count > 1);
        Assert.Collection(changes, id => Assert.Equal(first.WorkspaceId, id), id => Assert.Equal(second.WorkspaceId, id));
    }

    [Fact]
    public async Task OwnerSelection_ChangesAnOpenChatAndRejectsOldRevisionsAndCrossWorkspaceSessions()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var catalog = new RegressionTestExtensionCatalog();
        await using var runtime = RegressionTestRuntime.Create(scope.Context, catalog);
        var store = runtime.GetRequiredService<AgentLocalStore>();
        var first = Assert.Single(store.ListWorkspaces());
        var second = runtime.GetRequiredService<AgentWorkspaceService>().CreateWorkspace("Another workspace");
        var session = Assert.Single(store.ListSessionsForWorkspace(second.WorkspaceId));
        var owner = catalog.AddOwnerRuntimeProvider(runtime.GetRequiredService<WorkerRuntime.AgentOwnerRuntimeProvider>());
        var preferences = new AgentChatSelectionStateService(owner);
        var resources = new AgentOwnerResources(catalog.GetServiceProviders<AgentAppServices.IAgentRuntimeService>(),
            catalog.RpcForCaller("younics.ai.agent"));
        await using var gateway = new AgentAppRuntimeGateway(owner, resources, selectionState: preferences);
        var snapshot = await gateway.LoadChatSnapshotAsync(new(PreferredWorkspaceId: first.WorkspaceId));
        var before = Assert.IsType<AgentChatPreferences>(snapshot.Preferences);
        Assert.Equal(first.WorkspaceId, snapshot.SelectedWorkspace!.WorkspaceId);
        var reloaded = new TaskCompletionSource<AgentChatSnapshotProjection>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.ChatSnapshotReloaded += value => reloaded.TrySetResult(value);
        gateway.CompleteChatSnapshot(snapshot, applied: true);

        var selection = new AgentChatSelection(snapshot.SelectedProfile!.ProfileId, second.WorkspaceId, session.SessionId);
        var update = new AgentChatPreferencesUpdate(before.RuntimeInstanceId, before.Revision, selection);
        await Assert.ThrowsAsync<SunderRpcException>(async () => await owner.UpdateChatPreferencesAsync(
            update with { Selection = selection with { WorkspaceId = first.WorkspaceId } }, default));
        var saved = await owner.UpdateChatPreferencesAsync(update, default);
        Assert.Equal(before.Revision + 1, saved.Revision);
        Assert.Equal(selection, saved.Selection);
        var current = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(session.SessionId, current.SelectedSession!.Session.SessionId);
        Assert.Equal(saved, current.Preferences);
        await preferences.ClearDeletedSessionAsync(second.WorkspaceId, Guid.NewGuid(), saved.RuntimeInstanceId, default);
        await preferences.ClearDeletedSessionAsync(second.WorkspaceId, session.SessionId, Guid.NewGuid().ToString("N"), default);
        Assert.Equal(saved, await owner.GetChatPreferencesAsync(new(), default));
        var conflict = update with { Selection = null, SendOnEnter = false };
        Assert.Equal(saved, await owner.UpdateChatPreferencesAsync(conflict, default));
        Assert.Equal(saved, await owner.UpdateChatPreferencesAsync(
            conflict with { ExpectedRevision = saved.Revision, ExpectedRuntimeInstanceId = Guid.NewGuid().ToString("N") }, default));
        var changed = await owner.UpdateChatPreferencesAsync(conflict with { ExpectedRevision = saved.Revision }, default);
        Assert.False(changed.SendOnEnter);
        Assert.Equal(saved.Selection, changed.Selection);
        await RuntimeSnapshotFixture.WaitUntilAsync(() => !preferences.SendOnEnter);
        var reopened = new AgentChatSelectionStateService(scope.Context);
        Assert.Equal(session.SessionId, await reopened.GetSelectedSessionIdAsync(second.WorkspaceId));
        await reopened.LoadPreferencesAsync(default);
        Assert.False(reopened.SendOnEnter);
    }

    [Fact]
    public async Task PreferenceCommit_ImportsLegacyKeysAndSerializesCompetingSelectionsEvenIfTheCallerLeaves()
    {
        using var scope = RegressionTestPackageScope.Create();
        var state = Assert.IsType<RegressionTestKeyValueStore>(scope.Context.Storage.State);
        var original = Guid.NewGuid();
        await state.SetValueAsync("agent.chat.selectedWorkspaceId", " first ");
        await state.SetValueAsync("agent.chat.selectedProfileId", " starter ");
        await state.SetValueAsync("agent.chat.sendOnEnter", "false");
        await state.SetValueAsync(PackageStorageKeyFactory.Create("agent.chat.selected-session", 1, "first"), original.ToString("N"));
        var events = new List<WorkerRuntime.AgentChatPreferences?>();
        var owner = new AgentChatPreferencesStore(state, "one", events.Add);
        var current = await owner.ReadAsync(new(), default);
        Assert.Equal(new WorkerRuntime.AgentChatSelection("starter", "first", original), current.Selection);
        Assert.False(current.SendOnEnter);
        using var canceled = new CancellationTokenSource();
        var gate = state.BlockNextWrite();
        var session = Guid.NewGuid();
        var pending = owner.UpdateAsync(new("one", 0, current.Selection with { SessionId = session }), canceled.Token);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(3));
        var competing = owner.UpdateAsync(new("one", 0, SendOnEnter: true), default);
        Assert.False(competing.IsCompleted);
        var abandoned = owner.UpdateAsync(new("one", 0, SendOnEnter: true), canceled.Token);
        canceled.Cancel();
        gate.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned.AsTask());
        var result = await pending;
        Assert.Equal(session, result.Selection.SessionId);
        Assert.Equal(result, await competing);
        Assert.Equal(result, Assert.Single(events));
        var switching = await owner.UpdateAsync(new("one", 1, new("starter", "second", null)), default);
        Assert.Equal(2, switching.Revision);
        var restarted = new AgentChatPreferencesStore(state, "two");
        Assert.Equal(result.Selection, (await restarted.ReadAsync(new("first"), default)).Selection);
        Assert.Equal(switching with { RuntimeInstanceId = "two" },
            await restarted.UpdateAsync(new("one", 2, SendOnEnter: true), default));
    }

    [Fact]
    public async Task LostPreferenceWriteReply_ResnapshotsAndRefusesToReuseTheCommittedRevision()
    {
        var state = new LostWriteReplyStore();
        var events = new List<WorkerRuntime.AgentChatPreferences?>();
        var workspaceChanges = 0;
        var owner = new AgentChatPreferencesStore(state, "one", events.Add, workspaceChanged: () => workspaceChanges++);
        var before = await owner.ReadAsync(new(), default);
        var selection = new WorkerRuntime.AgentChatSelection("starter", "workspace", Guid.NewGuid());
        await Assert.ThrowsAsync<IOException>(() => owner.UpdateAsync(new("one", before.Revision, selection), default).AsTask());
        Assert.Null(Assert.Single(events));
        Assert.Equal(1, workspaceChanges);
        Assert.Equal(selection.WorkspaceId, await AgentChatPreferencesStore.ReadWorkspaceAsync(state, default));
        var recovered = await owner.UpdateAsync(new("one", before.Revision, SendOnEnter: false), default);
        Assert.Equal(before with { Selection = selection, Revision = before.Revision + 1 }, recovered);
        Assert.Single(events);
        Assert.Equal(1, workspaceChanges);
    }

    [Theory]
    [InlineData(0)] // stale revision
    [InlineData(1)] // unchanged preference
    public async Task PreferenceUpdate_CancellationDuringLoadPrecedesEarlyReply(long revision)
    {
        using var caller = new CancellationTokenSource();
        var state = new CancelAfterReadStore(caller);
        var saved = await new AgentChatPreferencesStore(state, "one")
            .UpdateAsync(new("one", 0, SendOnEnter: false), default);
        var events = new List<WorkerRuntime.AgentChatPreferences?>();
        var owner = new AgentChatPreferencesStore(state, "one", events.Add);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            owner.UpdateAsync(new("one", revision, SendOnEnter: false), caller.Token).AsTask());
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(saved, await owner.ReadAsync(new(), default));
        Assert.Empty(events);
    }

    private sealed class CancelAfterReadStore(CancellationTokenSource caller) : InMemoryPackageKeyValueStore, IPackageKeyValueStore
    {
        async Task<string?> IPackageKeyValueStore.GetValueAsync(string key, CancellationToken cancellationToken)
        {
            var result = await GetValueAsync(key, cancellationToken);
            if (cancellationToken == caller.Token) caller.Cancel();
            return result;
        }
    }

    private sealed class LostWriteReplyStore : InMemoryPackageKeyValueStore, IPackageKeyValueStore
    {
        async Task IPackageKeyValueStore.SetValueAsync(string key, string value, CancellationToken cancellationToken)
        {
            await SetValueAsync(key, value, cancellationToken);
            throw new IOException("Lost acknowledgement after committing the selection.");
        }
    }

    [Fact]
    public async Task PreferenceRead_FromThePreviousRuntimeCannotReplaceTheNewerInstance()
    {
        var stub = new DelayedRead();
        var preferences = new AgentChatSelectionStateService(stub);
        var first = new AgentChatPreferences("one", 90, new(null, "first", null), true);
        preferences.Observe(first);
        var pending = preferences.LoadPreferencesAsync(default);
        preferences.Observe(new("two", 1, new(null, "other", null), false));
        stub.Response.SetResult(first with { Revision = 91 });
        await pending;
        Assert.False(preferences.SendOnEnter);
    }

    private sealed class DelayedRead : OwnerServiceStub
    {
        public readonly TaskCompletionSource<AgentChatPreferences> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<TResponse> RespondAsync<TRequest, TResponse>(TRequest request, CancellationToken cancellationToken)
        {
            Assert.IsType<AgentChatPreferencesRequest>(request);
            return Assert.IsType<TResponse>(await Response.Task.WaitAsync(cancellationToken));
        }
        public override IAsyncEnumerable<TEvent> ObserveAsync<TRequest, TEvent>(TRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task ChatSelection_UsesPortablePhysicalKeyForImportedWorkspaceId()
    {
        using var scope = RegressionTestPackageScope.Create();
        var workspaceId = " imported:/\u65E5\u672C\u8A9E workspace/" + new string('w', 300);
        var sessionId = Guid.NewGuid();
        var selections = new AgentChatSelectionStateService(scope.Context);

        await selections.SaveSelectedSessionIdAsync(workspaceId, sessionId);

        Assert.Equal(sessionId, await selections.GetSelectedSessionIdAsync(workspaceId));
        var key = Assert.Single(await scope.Context.Storage.State.ListKeysAsync());
        Assert.True(PackageStorageValidation.IsValidKey(key));
        Assert.Equal(
            PackageStorageKeyFactory.Create("agent.chat.selected-session", 1, workspaceId.Trim()),
            key);
    }

    [Fact]
    public async Task ChatSelection_IsWorkspaceScopedIncludingUnassignedAndNeverWritesGlobalSession()
    {
        Assert.Equal(AgentWorkspaceService.UnassignedSessionsWorkspaceId, AgentWorkspaceDefaults.UnassignedSessionsWorkspaceId);
        using var scope = RegressionTestPackageScope.Create();
        var selections = new AgentChatSelectionStateService(scope.Context);
        var first = Guid.NewGuid();
        var unassigned = Guid.NewGuid();
        await selections.SaveSelectedSessionIdAsync("workspace", first);
        await selections.SaveSelectedSessionIdAsync(AgentWorkspaceService.UnassignedSessionsWorkspaceId, unassigned);
        await selections.SaveSelectedSessionIdAsync((string?)null, Guid.NewGuid());

        Assert.Equal(first, await selections.GetSelectedSessionIdAsync("workspace"));
        Assert.Equal(unassigned, await selections.GetSelectedSessionIdAsync(AgentWorkspaceService.UnassignedSessionsWorkspaceId));
        Assert.Null(await selections.GetSelectedSessionIdAsync((string?)null));
        Assert.Null(await scope.Context.Storage.State.GetValueAsync("agent.chat.selectedSessionId"));
    }
}
