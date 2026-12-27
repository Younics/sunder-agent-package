extern alias AgentApp;

using System.Reflection;
using AgentApp::Sunder.Package.Agent.Contracts.Contracts;
using AgentApp::Sunder.Package.Agent.Contracts.Models;
using AgentAppServiceIdentity = AgentApp::Sunder.Package.Agent.Contracts.Models.AgentServiceIdentity;
using AgentApp::Sunder.Package.Agent.PackageViews;
using AgentApp::Sunder.Package.Agent.Protocol;
using AgentApp::Sunder.Package.Agent.Runtime;
using AgentApp::Sunder.Package.Agent.Services;
using Sunder.Sdk.Services;
using Xunit;
using AppServices = AgentApp::Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using AppPresentationScope = AgentApp::Sunder.Package.Agent.Shared.Presentation.PresentationTaskScope;
using AppPresentationDispatcher = AgentApp::Sunder.Package.Agent.Shared.Presentation.IPresentationDispatcher;

namespace Sunder.Package.Agent.Tests;

public sealed class WorkspaceExecutionTargetAuthorityRaceTests
{
    [Fact]
    public async Task TargetRefreshes_PreserveNewerSelectionAndRejectOutOfOrderCompletion()
    {
        var workspaceGateway = new RuntimeWorkspaceGateway();
        var executionGateway = new DeferredExecutionGateway(
            Target("alpha"),
            Target("beta"));
        await using var editors = new FakeServiceCatalog<AppServices.IWorkspaceEditorService>(
            CurrentPublicRpcDescriptors.Get(RegressionTestAppBindings.WorkspaceEditors));
        using var viewModel = new AgentWorkspacesViewModel(
            workspaceGateway,
            executionGateway,
            editors,
            settingsNavigationService: null,
            uiDispatcher: new InlineWorkspaceDispatcher());
        await viewModel.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.SelectedExecutionTarget = viewModel.ExecutionTargets.Single(
            target => target.TargetId == "alpha");

        workspaceGateway.RaiseConnected();
        await executionGateway.FirstRefresh.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var staleRefresh = viewModel.CurrentExecutionTargetRefresh;
        viewModel.SelectedExecutionTarget = viewModel.ExecutionTargets.Single(
            target => target.TargetId == "beta");

        workspaceGateway.RaiseConnected();
        await executionGateway.SecondRefresh.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var currentRefresh = viewModel.CurrentExecutionTargetRefresh;
        executionGateway.SecondRefresh.Complete(
            [Target("alpha"), Target("beta"), Target("current-only")]);
        await currentRefresh.WaitAsync(TimeSpan.FromSeconds(2));

        executionGateway.FirstRefresh.Complete(
            [Target("alpha"), Target("beta"), Target("stale-only")]);
        await staleRefresh.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("beta", viewModel.SelectedExecutionTarget?.TargetId);
        Assert.Contains(viewModel.ExecutionTargets, target => target.TargetId == "current-only");
        Assert.DoesNotContain(viewModel.ExecutionTargets, target => target.TargetId == "stale-only");
    }

    [Fact]
    public async Task CatalogChangeDuringInitialization_ReplaysTargetRefresh()
    {
        var workspaceGateway = new BlockingInitializationWorkspaceGateway();
        var executionGateway = new CatalogReplayExecutionGateway();
        await using var editors = new FakeServiceCatalog<AppServices.IWorkspaceEditorService>(
            CurrentPublicRpcDescriptors.Get(RegressionTestAppBindings.WorkspaceEditors));
        using var viewModel = new AgentWorkspacesViewModel(
            workspaceGateway,
            executionGateway,
            editors,
            settingsNavigationService: null,
            uiDispatcher: new InlineWorkspaceDispatcher());

        var initialization = viewModel.InitializeAsync();
        await workspaceGateway.InitializationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await editors.WatchRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        editors.Add(new NoOpWorkspaceEditorContributor());

        // Use the VM's own snapshot/watch boundary, not an independent watcher or
        // ambient native dispatcher. Keep initialization blocked until that same
        // consumer processes the intended change-during-initialization event.
        var pendingRefresh = typeof(AgentWorkspacesViewModel).GetField(
            "_initializationCatalogRefreshPending", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using (var observed = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            while (!(bool)pendingRefresh.GetValue(viewModel)!)
                await Task.Delay(1, observed.Token);
        }
        workspaceGateway.ReleaseInitialization.TrySetResult();
        await initialization.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(2, executionGateway.LoadCount);
        Assert.Contains(viewModel.ExecutionTargets, target => target.TargetId == "catalog-replay");
    }

    private static AgentExecutionTargetDescriptor Target(string id)
        => new("test", id, id, null, SupportsShell: false, SupportsFiles: false);

    [Fact]
    public async Task WorkspaceInitialization_ServiceCancellationBeforeQuitDoesNotEscapeToDispatcher()
    {
        var gateway = new BlockingInitializationWorkspaceGateway();
        await using var editors = new FakeServiceCatalog<AppServices.IWorkspaceEditorService>(
            CurrentPublicRpcDescriptors.Get(RegressionTestAppBindings.WorkspaceEditors));
        using var view = new AgentWorkspacesViewModel(gateway, new CatalogReplayExecutionGateway(),
            editors, null, new InlineWorkspaceDispatcher());
        var scope = (AppPresentationScope)typeof(AgentWorkspacesViewModel)
            .GetField("_tasks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        var context = new PausedInitializationContext();
        using var service = new CancellationTokenSource();

        // Reconnection starts initialization inside the view's own task scope.
        // Let discovery stop before Quit cancels that scope on the UI thread.
        await context.Start(() =>
        {
            gateway.RaiseConnected();
            return gateway.InitializationStarted.Task;
        }).WaitAsync(TimeSpan.FromSeconds(2));
        service.Cancel();
        gateway.ReleaseInitialization.SetCanceled(service.Token);
        var resume = await context.Pending.Task.WaitAsync(TimeSpan.FromSeconds(2));
        view.Dispose();
        resume();
        await scope.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, context.FollowUp.PostCount);
        Assert.False(view.HasStatusText);
    }

    [Fact]
    public async Task Reconnect_UsesDisplayedWorkspaceBindingsWhileDashboardIsReloading()
    {
        var workspace = new AgentWorkspaceRecord("ws", "Workspace", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var binding = new AgentWorkspaceBindingRecord("b", "ws", "targets", "alpha",
            AgentWorkspaceBindingRoles.PrimaryExecutionTarget, true, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var gateway = new SnapshotWorkspaceGateway(new(1, [], [workspace], [binding]));
        var execution = new DeferredExecutionGateway(Target("alpha"), Target("beta"));
        await using var editors = new FakeServiceCatalog<AppServices.IWorkspaceEditorService>(
            CurrentPublicRpcDescriptors.Get(RegressionTestAppBindings.WorkspaceEditors));
        using var view = new AgentWorkspacesViewModel(gateway, execution, editors, null, new InlineWorkspaceDispatcher());
        await view.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(2));
        view.ActivateWorkspace(workspace);
        Assert.Equal("alpha", view.SelectedExecutionTarget?.TargetId);

        gateway.RaiseConnected();
        await execution.FirstRefresh.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        execution.FirstRefresh.Complete([Target("alpha"), Target("beta")]);
        await view.CurrentExecutionTargetRefresh.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("alpha", view.SelectedExecutionTarget?.TargetId);
        gateway.Reload.SetResult(new(2, [], [workspace], [binding with { ContributionId = "beta" }]));
        await view.CurrentRuntimeRefresh.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("beta", view.SelectedExecutionTarget?.TargetId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetRefreshOwnerStop_ContainsOnlyItsExactLinkedCancellation(bool foreignCancellation)
    {
        var workspaceGateway = new RuntimeWorkspaceGateway();
        var executionGateway = new RetiredRequestExecutionGateway();
        await using var editors = new FakeServiceCatalog<AppServices.IWorkspaceEditorService>(
            CurrentPublicRpcDescriptors.Get(RegressionTestAppBindings.WorkspaceEditors));
        using var viewModel = new AgentWorkspacesViewModel(workspaceGateway, executionGateway, editors,
            settingsNavigationService: null, uiDispatcher: new InlineWorkspaceDispatcher());
        await viewModel.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var failures = new Sunder.Package.Agent.TestSupport.FailureRecordingSynchronizationContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(failures);
            workspaceGateway.RaiseConnected();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        var requestToken = await executionGateway.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var refresh = viewModel.CurrentExecutionTargetRefresh;
        var scope = (AppPresentationScope)typeof(AgentWorkspacesViewModel)
            .GetField("_tasks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewModel)!;
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var failure = new OperationCanceledException(foreignCancellation ? foreign.Token : requestToken);
        try
        {
            viewModel.Dispose();
            Assert.True(requestToken.IsCancellationRequested);
            executionGateway.Release.TrySetException(failure);
            if (foreignCancellation)
            {
                Assert.Same(failure, await Assert.ThrowsAsync<OperationCanceledException>(
                    () => refresh.WaitAsync(TimeSpan.FromSeconds(2))));
                Assert.Same(failure, await failures.Failure.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            else
            {
                await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        finally
        {
            executionGateway.Release.TrySetResult([]);
            await scope.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(foreignCancellation ? 1 : 0, failures.Exceptions.Count);
    }

    private sealed class InlineWorkspaceDispatcher : AppPresentationDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class RetiredRequestExecutionGateway : IAgentExecutionGateway
    {
        private int _loads;
        internal TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<IReadOnlyList<AgentExecutionTargetDescriptor>> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<AgentExecutionTargetDescriptor>> ListTargetsAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _loads) == 1)
                return Task.FromResult<IReadOnlyList<AgentExecutionTargetDescriptor>>([]);
            Started.TrySetResult(cancellationToken);
            return Release.Task;
        }

        public Task<AgentExecutionTargetWarmupResult> WarmWorkspaceAsync(AgentWorkspaceRecord workspace,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DeferredExecutionGateway(
        params AgentExecutionTargetDescriptor[] initialTargets) :
        IAgentExecutionGateway
    {
        private int _loadCount;

        public DeferredResult<IReadOnlyList<AgentExecutionTargetDescriptor>> FirstRefresh { get; } = new();

        public DeferredResult<IReadOnlyList<AgentExecutionTargetDescriptor>> SecondRefresh { get; } = new();

        public Task<AgentExecutionTargetWarmupResult> WarmWorkspaceAsync(
            AgentWorkspaceRecord workspace,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<AgentExecutionTargetDescriptor>> ListTargetsAsync(
            CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _loadCount) switch
            {
                1 => Task.FromResult<IReadOnlyList<AgentExecutionTargetDescriptor>>(initialTargets),
                2 => FirstRefresh.WaitAsync(),
                3 => SecondRefresh.WaitAsync(),
                _ => throw new InvalidOperationException("Unexpected execution-target load."),
            };
    }

    private sealed class CatalogReplayExecutionGateway :
        IAgentExecutionGateway
    {
        private int _loadCount;

        public int LoadCount => Volatile.Read(ref _loadCount);

        public Task<AgentExecutionTargetWarmupResult> WarmWorkspaceAsync(
            AgentWorkspaceRecord workspace,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<AgentExecutionTargetDescriptor>> ListTargetsAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentExecutionTargetDescriptor>>(
                Interlocked.Increment(ref _loadCount) == 1
                    ? []
                    : [Target("catalog-replay")]);
    }

    private sealed class SnapshotWorkspaceGateway(AgentDashboardProjection initial) : RuntimeWorkspaceGateway, IAgentDashboardLoader
    {
        private int _loads;
        public TaskCompletionSource<AgentDashboardProjection> Reload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action? DashboardInvalidated { add { } remove { } }
        public Task<AgentDashboardProjection> LoadDashboardAsync(CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _loads) == 1 ? Task.FromResult(initial) : Reload.Task.WaitAsync(cancellationToken);
        public override IReadOnlyList<AgentWorkspaceBindingRecord> ListBindings(string workspaceId)
            => throw new InvalidOperationException("The invalidatable gateway cache cannot be read synchronously.");
    }

    private class RuntimeWorkspaceGateway : EmptyWorkspaceGateway, IAgentRuntimeAvailability
    {
        public event Action<AgentRuntimeConnectionState>? ConnectionStateChanged;

        public AgentRuntimeConnectionState ConnectionState { get; private set; }

        public bool IsRuntimeAvailable => ConnectionState == AgentRuntimeConnectionState.Connected;

        public void RaiseConnected()
        {
            ConnectionState = AgentRuntimeConnectionState.Connected;
            ConnectionStateChanged?.Invoke(ConnectionState);
        }
    }

    private sealed class BlockingInitializationWorkspaceGateway : RuntimeWorkspaceGateway
    {
        public TaskCompletionSource InitializationStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseInitialization { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            InitializationStarted.TrySetResult();
            return ReleaseInitialization.Task.WaitAsync(cancellationToken);
        }
    }

    private abstract class EmptyWorkspaceGateway : IAgentWorkspaceGateway
    {
        public event Action? WorkspacesChanged
        {
            add { }
            remove { }
        }

        public IReadOnlyList<AgentWorkspaceRecord> ListWorkspaces() => [];

        public AgentWorkspaceRecord? GetWorkspace(string workspaceId) => null;

        public AgentWorkspaceRecord CreateWorkspace(string displayName) => throw new NotSupportedException();

        public void SaveWorkspace(string workspaceId, string displayName, string? description)
            => throw new NotSupportedException();

        public void SaveWorkspaceAggregate(
            string workspaceId,
            string displayName,
            string? description,
            IReadOnlyList<AgentWorkspacePathRecord> paths,
            IReadOnlyList<AgentWorkspaceDocumentRecord> documents,
            string? executionTargetId)
            => throw new NotSupportedException();

        public Task DeleteWorkspaceAsync(string workspaceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public virtual IReadOnlyList<AgentWorkspaceBindingRecord> ListBindings(string workspaceId) => [];

        public AgentWorkspaceBindingRecord SavePrimaryExecutionBinding(
            string workspaceId,
            string contributionId,
            string displayRole = AgentWorkspaceBindingRoles.PrimaryExecutionTarget)
            => throw new NotSupportedException();

        public virtual Task InitializeAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoOpWorkspaceEditorContributor : IAgentWorkspaceEditorContributor
    {
        public string ContributorId => "catalog-replay-editor";

        public ValueTask<AgentAppServiceIdentity> DescribeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<AgentAppServiceIdentity>(new AgentAppServiceIdentity(ContributorId, ContributorId));
        }

        public bool CanEdit(AgentWorkspaceEditorContext context) => false;

        public ValueTask<bool> CanEditAsync(AgentWorkspaceEditorContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(CanEdit(context));
        }

        public ValueTask<IReadOnlyList<AgentEditorSection>> GetSectionsAsync(
            AgentWorkspaceEditorContext context,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentEditorSection>>([]);

        public ValueTask<AgentEditorSaveResult> SaveSectionAsync(
            AgentWorkspaceEditorContext context,
            AgentEditorSaveRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(AgentEditorSaveResult.Ok("Saved."));
    }

    private sealed class DeferredResult<T>
    {
        private readonly TaskCompletionSource<T> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<T> WaitAsync()
        {
            Started.TrySetResult();
            return await _completion.Task.ConfigureAwait(false);
        }

        public void Complete(T value) => _completion.TrySetResult(value);
    }
}
