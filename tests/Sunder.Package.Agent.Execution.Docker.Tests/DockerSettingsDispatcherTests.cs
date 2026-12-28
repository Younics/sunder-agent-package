extern alias DockerPackage;

using System.Collections.Concurrent;
using System.ComponentModel;
using DockerPackage::Sunder.Package.Agent.Execution.Docker;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Services;
using Xunit;
using DockerPresentationDispatcher = DockerPackage::Sunder.Package.Agent.Shared.Presentation.IPresentationDispatcher;
using DockerPresentationService = DockerPackage::Sunder.Generated.Packages.Younics_Ai_Agent_Execution_Docker_Services.IPresentationService;

namespace Sunder.Package.Agent.Execution.Local.Tests;

public sealed class DockerSettingsDispatcherTests
{
    [Fact]
    public async Task WorkerProcessCallback_AppliesImageRefreshOnPresentationDispatcher()
    {
        using var dispatcher = new DockerTestPresentationDispatcher();
        var runtime = new ControlledDockerRuntimeClient();
        using var viewModel = new DockerExecutionSettingsViewModel(
            runtime,
            logger: null,
            uiDispatcher: dispatcher);
        await InitializeAsync(viewModel, runtime);
        var row = Assert.Single(viewModel.Images);
        var published = ObservePropertyThread(row, nameof(DockerImageRowViewModel.Status));

        var workerThread = await runtime.RaiseDockerPullChangedFromWorkerAsync();
        await runtime.Requests[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runtime.Requests[1].Response.TrySetResult(SettingsResponse(
            new DockerImageDefinition("example:latest", DockerImageStatus.Failed, null, "pull failed"),
            catalogRevision: 2));
        var publicationThread = await published.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.WaitForRefreshAsync();

        Assert.NotEqual(workerThread, publicationThread);
        Assert.Equal(dispatcher.ThreadId, publicationThread);
        Assert.Equal(DockerImageStatus.Failed, row.Status);
    }

    [Fact]
    public async Task WorkerProcessCallback_ReportsProtocolFailureOnPresentationDispatcher()
    {
        using var dispatcher = new DockerTestPresentationDispatcher();
        var runtime = new ControlledDockerRuntimeClient();
        using var viewModel = new DockerExecutionSettingsViewModel(
            runtime,
            logger: null,
            uiDispatcher: dispatcher);
        await InitializeAsync(viewModel, runtime);
        var published = ObservePropertyThread(viewModel, nameof(DockerExecutionSettingsViewModel.StatusText));

        var workerThread = await runtime.RaiseDockerPullChangedFromWorkerAsync();
        await runtime.Requests[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runtime.Requests[1].Response.TrySetResult(new DockerExecutionOperationResponse(
            Images: [Image(DockerImageStatus.Ready)],
            CatalogRevision: null));
        var publicationThread = await published.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.WaitForRefreshAsync();

        Assert.NotEqual(workerThread, publicationThread);
        Assert.Equal(dispatcher.ThreadId, publicationThread);
        Assert.Equal("docker.protocol.invalid-response", viewModel.RuntimeErrorCode);
    }

    [Fact]
    public async Task WorkerProcessCallback_ReportsRefreshFailureOnPresentationDispatcher()
    {
        using var dispatcher = new DockerTestPresentationDispatcher();
        var runtime = new ControlledDockerRuntimeClient();
        using var viewModel = new DockerExecutionSettingsViewModel(
            runtime,
            logger: null,
            uiDispatcher: dispatcher);
        await InitializeAsync(viewModel, runtime);
        var published = ObservePropertyThread(viewModel, nameof(DockerExecutionSettingsViewModel.StatusText));
        var workerThread = await runtime.RaiseDockerPullChangedFromWorkerAsync();
        await runtime.Requests[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runtime.Requests[1].Response.TrySetException(new IOException("private catalog failure"));
        var publicationThread = await published.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.WaitForRefreshAsync();

        Assert.NotEqual(workerThread, publicationThread);
        Assert.Equal(dispatcher.ThreadId, publicationThread);
        Assert.Equal("docker.presentation.failed", viewModel.RuntimeErrorCode);
        Assert.DoesNotContain("private catalog failure", viewModel.StatusText);
    }

    [Fact]
    public async Task ImageWatchWaitsForAdmissionAndDoesNotOverwriteAnUnsavedSettingsEdit()
    {
        using var dispatcher = new DockerTestPresentationDispatcher();
        var runtime = new ControlledDockerRuntimeClient();
        using var viewModel = new DockerExecutionSettingsViewModel(runtime, uiDispatcher: dispatcher);
        await InitializeAsync(viewModel, runtime);
        await dispatcher.InvokeAsync(() => viewModel.TimeoutSeconds = "417");
        var pull = viewModel.PullSelectedImageCommand.ExecuteAsync(null);
        await runtime.Requests[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.RaiseDockerPullChangedFromWorkerAsync();
        var id = Guid.NewGuid();
        var active = SettingsResponse(Image(DockerImageStatus.NotPulled), 2) with
        {
            Pulls = [new DockerImagePull(id, "example:latest", true, false)]
        };
        runtime.Requests[1].Response.SetResult(active);
        await pull.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.Requests[2].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var row = Assert.Single(viewModel.Images);
        Assert.Equal("Queued", row.StatusText);
        Assert.False(viewModel.CanPullSelectedImage);
        var changed = ObservePropertyThread(row, nameof(row.StatusText));
        runtime.Requests[2].Response.SetResult(active with { Pulls = [active.Pulls![0] with { Queued = false }] });
        await changed.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.WaitForRefreshAsync();
        Assert.Equal("Pulling", row.StatusText);
        Assert.Equal("417", viewModel.TimeoutSeconds);
        Assert.True(viewModel.CanCancelPull);
        var cancel = viewModel.CancelPullCommand.ExecuteAsync(null);
        await runtime.Requests[3].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(id, runtime.CancelledId);
        runtime.Requests[3].Response.SetResult(SettingsResponse(Image(DockerImageStatus.NotPulled), 3));
        await cancel.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(row, viewModel.SelectedImage);
        Assert.False(viewModel.CanCancelPull);
        Assert.True(viewModel.CanPullSelectedImage);
    }

    [Fact]
    public async Task LateWatchReadCannotReplaceAnInteractivePullOrLoseTheNextRefresh()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var dispatcher = new DockerTestPresentationDispatcher();
        var runtime = new ControlledDockerRuntimeClient();
        using var viewModel = new DockerExecutionSettingsViewModel(runtime, uiDispatcher: dispatcher);
        await InitializeAsync(viewModel, runtime);
        var row = Assert.Single(viewModel.Images);
        await runtime.RaiseDockerPullChangedFromWorkerAsync();
        await runtime.Requests[1].Started.Task.WaitAsync(token);
        var command = viewModel.PullSelectedImageCommand.ExecuteAsync(null);
        await runtime.Requests[2].Started.Task.WaitAsync(token);
        runtime.Requests[2].Response.SetResult(SettingsResponse(Image(DockerImageStatus.NotPulled), 2) with
        {
            Pulls = [new DockerImagePull(Guid.NewGuid(), row.ImageReference, false, false)]
        });
        await command.WaitAsync(token);
        runtime.Requests[1].Response.SetResult(SettingsResponse(Image(DockerImageStatus.Failed), 1));
        await runtime.Requests[3].Started.Task.WaitAsync(token);
        Assert.Equal("Pulling", row.StatusText);
        Assert.False(viewModel.HasRuntimeError);
        var changed = ObservePropertyThread(row, nameof(row.Status));
        runtime.Requests[3].Response.SetResult(SettingsResponse(Image(DockerImageStatus.Ready), 3));
        await changed.WaitAsync(token);
        await runtime.WaitForRefreshAsync();
        Assert.Equal("Ready", row.StatusText);
        Assert.Same(row, viewModel.SelectedImage);
    }

    [Fact]
    public async Task WorkerStartedCommand_PublishesBusyTransitionsOnPresentationDispatcher()
    {
        using var dispatcher = new DockerTestPresentationDispatcher();
        var runtime = new ControlledDockerRuntimeClient();
        using var viewModel = new DockerExecutionSettingsViewModel(
            runtime,
            logger: null,
            uiDispatcher: dispatcher);
        await InitializeAsync(viewModel, runtime);
        await dispatcher.InvokeAsync(() => viewModel.NewImageReference = "added:latest");
        var transitions = new ConcurrentQueue<(bool IsBusy, int ThreadId)>();
        var busyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busyCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName != nameof(DockerExecutionSettingsViewModel.IsBusy))
            {
                return;
            }

            transitions.Enqueue((viewModel.IsBusy, Environment.CurrentManagedThreadId));
            if (viewModel.IsBusy)
            {
                busyStarted.TrySetResult();
            }
            else
            {
                busyCompleted.TrySetResult();
            }
        };

        var workerThread = 0;
        var command = Task.Run(async () =>
        {
            workerThread = Environment.CurrentManagedThreadId;
            await viewModel.AddImageCommand.ExecuteAsync(null);
        });
        await busyStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.Requests[1].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runtime.Requests[1].Response.TrySetResult(SettingsResponse(
            new DockerImageDefinition("added:latest", DockerImageStatus.Ready, null, null),
            catalogRevision: 2));
        await command.WaitAsync(TimeSpan.FromSeconds(2));
        await busyCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotEqual(dispatcher.ThreadId, workerThread);
        Assert.Equal(new[] { true, false }, transitions.Select(transition => transition.IsBusy));
        Assert.All(transitions, transition => Assert.Equal(dispatcher.ThreadId, transition.ThreadId));
    }

    private static async Task InitializeAsync(
        DockerExecutionSettingsViewModel viewModel,
        ControlledDockerRuntimeClient runtime)
    {
        var initialization = viewModel.InitializeAsync();
        await runtime.Requests[0].Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        runtime.Requests[0].Response.TrySetResult(SettingsResponse(
            Image(DockerImageStatus.Ready),
            catalogRevision: 1));
        await initialization.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.OnNavigationPresentedAsync(new PackageViewNavigationContext("settings:test", new Dictionary<string, string?>()));
    }

    private static Task<int> ObservePropertyThread(INotifyPropertyChanged source, string propertyName)
    {
        var published = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == propertyName)
            {
                published.TrySetResult(Environment.CurrentManagedThreadId);
            }
        };
        return published.Task;
    }

    private static DockerExecutionOperationResponse SettingsResponse(
        DockerImageDefinition image,
        long catalogRevision)
        => new(
            TimeoutSeconds: "300",
            DockerCliPath: string.Empty,
            Images: [image],
            CatalogRevision: catalogRevision);

    private static DockerImageDefinition Image(DockerImageStatus status)
        => new("example:latest", status, null, null);

    private sealed class ControlledDockerRuntimeClient : DockerPresentationService
    {
        private int _requestIndex;

        public PendingRequest[] Requests { get; } =
            Enumerable.Range(0, 8).Select(_ => new PendingRequest()).ToArray();

        public ValueTask<SunderContent> GetSettingsAsync(CancellationToken cancellationToken = default)
            => ExecuteCatalogAsync(cancellationToken);

        public ValueTask<SunderContent> GetPortableSettingsAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Native settings must include the executable.");

        public ValueTask<DockerExecutionOperationResponse> SaveTimeoutAsync(string? timeoutSeconds, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Native settings save the executable and timeout together.");

        public ValueTask<SunderContent> AddImageAsync(string? imageReference, CancellationToken cancellationToken = default)
            => ExecuteCatalogAsync(cancellationToken);

        public ValueTask<SunderContent> DeleteImageAsync(string? imageReference, CancellationToken cancellationToken = default)
            => ExecuteCatalogAsync(cancellationToken);

        public ValueTask<SunderContent> RefreshImageAsync(string? imageReference, CancellationToken cancellationToken = default)
            => ExecuteCatalogAsync(cancellationToken);

        public ValueTask<SunderContent> RefreshImagesAsync(CancellationToken cancellationToken = default)
            => ExecuteCatalogAsync(cancellationToken);

        public ValueTask<SunderContent> StartPullAsync(string? imageReference, CancellationToken cancellationToken = default)
            => ExecuteCatalogAsync(cancellationToken);

        public Guid? CancelledId { get; private set; }

        public ValueTask<SunderContent> CancelPullAsync(Guid pullId, CancellationToken cancellationToken = default)
        {
            CancelledId = pullId;
            return ExecuteCatalogAsync(cancellationToken);
        }

        private readonly TaskCompletionSource<Guid> _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _refreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitForRefreshAsync() => _refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        public async IAsyncEnumerable<Guid> WatchImagesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // A property change can precede the refresh's final dispatch. The
            // reader advances or disposes this iterator only after that work.
            if (!_refreshed.Task.IsCompleted)
            {
                var version = await _changed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                try { yield return version; }
                finally { _refreshed.TrySetResult(); }
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public Task<int> RaiseDockerPullChangedFromWorkerAsync() => Task.Run(() =>
        {
            _changed.SetResult(Guid.NewGuid());
            return Environment.CurrentManagedThreadId;
        });

        public ValueTask<DockerExecutionOperationResponse> SaveSettingsAsync(
            string? timeoutSeconds,
            string? dockerCliPath,
            CancellationToken cancellationToken = default)
            => ExecuteAsync(cancellationToken);

        public ValueTask<DockerExecutionOperationResponse> TestDockerAsync(CancellationToken cancellationToken = default)
            => ExecuteAsync(cancellationToken);

        private async ValueTask<SunderContent> ExecuteCatalogAsync(CancellationToken cancellationToken)
            => DockerPresentationTestContent.Create(await ExecuteAsync(cancellationToken));

        private async ValueTask<DockerExecutionOperationResponse> ExecuteAsync(
            CancellationToken cancellationToken)
        {
            var pending = Requests[Interlocked.Increment(ref _requestIndex) - 1];
            pending.Started.TrySetResult();
            return await pending.Response.Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private sealed class PendingRequest
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<DockerExecutionOperationResponse> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DockerTestPresentationDispatcher : DockerPresentationDispatcher, IDisposable
    {
        private readonly BlockingCollection<WorkItem> _queue = new();
        private readonly Thread _thread;
        private readonly TaskCompletionSource<int> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DockerTestPresentationDispatcher()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "Docker test presentation dispatcher",
            };
            _thread.Start();
            ThreadId = _started.Task.GetAwaiter().GetResult();
        }

        public int ThreadId { get; }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == ThreadId;

        public Task InvokeAsync(Action action)
        {
            if (CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(new WorkItem(action, completion));
            return completion.Task;
        }

        private void Run()
        {
            _started.SetResult(Environment.CurrentManagedThreadId);
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                try
                {
                    item.Action();
                    item.Completion.SetResult();
                }
                catch (Exception exception)
                {
                    item.Completion.SetException(exception);
                }
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join();
            _queue.Dispose();
        }

        private sealed record WorkItem(Action Action, TaskCompletionSource Completion);
    }
}
