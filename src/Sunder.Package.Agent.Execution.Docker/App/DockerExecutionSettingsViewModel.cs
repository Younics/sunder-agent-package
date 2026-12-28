using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Sunder.Package.Agent.Shared.Presentation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Generated.Packages.Younics_Ai_Agent_Execution_Docker_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Execution.Docker;

public sealed partial class DockerExecutionSettingsViewModel : ObservableObject,
    IPackageViewNavigationPreparationTarget,
    IDisposable
{
    private readonly PresentationTaskScope _tasks;
    private readonly LatestRequestCoordinator _requests = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _initializationSyncRoot = new();
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly ILogger? _logger;
    private const string ImageListChannel = "docker-images";
    private const string FullSettingsChannel = "docker-settings";

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } =
        [DockerExecutionPresentationDefaults.TimeoutKey, DockerExecutionPresentationDefaults.DockerCliPathKey];

    private readonly IPresentationService _presentationClient;
    private Guid? _imageVersion;
    private long _imageSequence;
    private bool _watching;
    private bool _suppressRevisionTracking;
    private bool _disposed;
    private long _busyGeneration;
    private long _selectionRevision;
    private long _newImageReferenceRevision;
    private long _timeoutRevision;
    private long _dockerCliPathRevision;
    private long _settingsRevision;
    private long _catalogRevision;
    private Task? _initialization;

    internal DockerExecutionSettingsViewModel(
        IPresentationService presentationClient,
        ILogger? logger = null,
        IPresentationDispatcher? uiDispatcher = null)
    {
        _presentationClient = presentationClient;
        _logger = logger;
        _uiDispatcher = uiDispatcher ?? PresentationDispatcher.Capture();
        _tasks = new PresentationTaskScope(ReportBackgroundTaskFailureAsync, _uiDispatcher.ShutdownToken);
        TimeoutSeconds = DockerExecutionPresentationDefaults.DefaultTimeoutSeconds;
        DockerCliPath = string.Empty;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Task initialization;
        lock (_initializationSyncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialization is null
                || LoadState == DockerSettingsLoadState.Error && _initialization.IsCompleted)
            {
                _initialization = InitializeCoreAsync();
            }
            initialization = _initialization;
        }

        return cancellationToken.CanBeCanceled
            ? initialization.WaitAsync(cancellationToken)
            : initialization;
    }

    public async ValueTask<bool> PrepareNavigationAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        if (LoadState is DockerSettingsLoadState.Uninitialized or DockerSettingsLoadState.Error)
        {
            await InitializeAsync(cancellationToken);
        }
        else if (LoadState == DockerSettingsLoadState.Ready)
        {
            await LoadSettingsSnapshotAsync(cancellationToken);
        }
        else
        {
            await InitializeAsync(cancellationToken);
        }
        return true;
    }

    public ValueTask OnNavigationPresentedAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_disposed && !_watching)
        {
            _watching = true;
            _tasks.Run(WatchImagesAsync);
        }
        return ValueTask.CompletedTask;
    }

    public ObservableCollection<DockerImageRowViewModel> Images { get; } = [];

    public bool HasImages => Images.Count > 0;

    public bool IsLoading => LoadState == DockerSettingsLoadState.Loading;

    public bool IsReady => LoadState == DockerSettingsLoadState.Ready;

    public bool IsError => LoadState == DockerSettingsLoadState.Error;

    public bool CanMutate => IsReady && !IsBusy && !_disposed;

    public bool HasRuntimeError => !string.IsNullOrWhiteSpace(RuntimeErrorCode);

    internal bool IsDisposed => _disposed;

    public bool CanAddImage => CanMutate && !string.IsNullOrWhiteSpace(NewImageReference);

    public bool CanUseSelectedImage => CanMutate && SelectedImage is { Status: not DockerImageStatus.Pulling };

    public bool CanPullSelectedImage => CanUseSelectedImage
        && SelectedImage?.Status != DockerImageStatus.NeedsAttention;

    public bool CanCancelPull => CanMutate && SelectedImage?.Pull is { Cancelling: false };

    public bool CanChooseExecutable => !OperatingSystem.IsBrowser();

    [ObservableProperty]
    private DockerImageRowViewModel? _selectedImage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyPropertyChangedFor(nameof(IsError))]
    [NotifyPropertyChangedFor(nameof(CanMutate))]
    private DockerSettingsLoadState _loadState;

    [ObservableProperty]
    private string _newImageReference = string.Empty;

    [ObservableProperty]
    private string _timeoutSeconds;

    private string _dockerCliPath = string.Empty;

    public string DockerCliPath
    {
        get => _dockerCliPath;
        private set
        {
            if (SetProperty(ref _dockerCliPath, value) && !_suppressRevisionTracking)
            {
                _dockerCliPathRevision++;
                _settingsRevision++;
            }
        }
    }

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string? _runtimeErrorCode;

    [ObservableProperty]
    private string? _runtimeCorrelationId;

    partial void OnSelectedImageChanged(DockerImageRowViewModel? value)
    {
        if (!_suppressRevisionTracking)
        {
            _selectionRevision++;
        }
        NotifySelectedImageCommands();
    }

    partial void OnNewImageReferenceChanged(string value)
    {
        if (!_suppressRevisionTracking)
        {
            _newImageReferenceRevision++;
        }
        AddImageCommand.NotifyCanExecuteChanged();
    }

    partial void OnTimeoutSecondsChanged(string value)
    {
        if (!_suppressRevisionTracking)
        {
            _timeoutRevision++;
            _settingsRevision++;
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        AddImageCommand.NotifyCanExecuteChanged();
        NotifySelectedImageCommands();
        RefreshAllImagesCommand.NotifyCanExecuteChanged();
        SaveSettingsCommand.NotifyCanExecuteChanged();
        TestDockerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddImage));
        OnPropertyChanged(nameof(CanUseSelectedImage));
    }

    partial void OnLoadStateChanged(DockerSettingsLoadState value)
    {
        RetryInitializationCommand.NotifyCanExecuteChanged();
        AddImageCommand.NotifyCanExecuteChanged();
        NotifySelectedImageCommands();
        RefreshAllImagesCommand.NotifyCanExecuteChanged();
        SaveSettingsCommand.NotifyCanExecuteChanged();
        TestDockerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddImage));
        OnPropertyChanged(nameof(CanUseSelectedImage));
        OnPropertyChanged(nameof(CanPullSelectedImage));
    }

    partial void OnRuntimeErrorCodeChanged(string? value)
        => OnPropertyChanged(nameof(HasRuntimeError));

    private async Task InitializeCoreAsync()
    {
        await InvokePresentationAsync(() => SetLoadState(DockerSettingsLoadState.Loading))
            .ConfigureAwait(false);
        await LoadSettingsSnapshotAsync(_lifetime.Token).ConfigureAwait(false);
    }

    private ValueTask<DockerExecutionOperationResponse> ReadSettingsAsync(CancellationToken token)
        => ReadCatalogAsync(CanChooseExecutable
            ? _presentationClient.GetSettingsAsync(token)
            : _presentationClient.GetPortableSettingsAsync(token), token);

    private async Task LoadSettingsSnapshotAsync(CancellationToken cancellationToken)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        var settingsRequest = _requests.Begin(FullSettingsChannel, linkedCancellation.Token);
        var imageRequest = _requests.Begin(ImageListChannel, linkedCancellation.Token);
        var selectionRevision = 0L;
        var timeoutRevision = 0L;
        var pathRevision = 0L;
        var settingsRevision = 0L;
        var snapshotCaptured = false;
        try
        {
            await InvokePresentationAsync(() =>
            {
                selectionRevision = _selectionRevision;
                timeoutRevision = _timeoutRevision;
                pathRevision = _dockerCliPathRevision;
                settingsRevision = _settingsRevision;
                snapshotCaptured = true;
            }).ConfigureAwait(false);
            if (!snapshotCaptured)
            {
                return;
            }

            var response = await RunOperationAsync(
                "GetSettings", ReadSettingsAsync,
                settingsRequest.CancellationToken,
                showBusy: false,
                () => _requests.IsCurrent(settingsRequest)).ConfigureAwait(false);
            if (response is null)
            {
                await InvokePresentationAsync(() =>
                {
                    if (!linkedCancellation.IsCancellationRequested
                        && _requests.IsCurrent(settingsRequest))
                    {
                        SetLoadState(DockerSettingsLoadState.Error);
                    }
                }).ConfigureAwait(false);
                return;
            }

            await InvokePresentationAsync(() =>
            {
                if (!_requests.IsCurrent(settingsRequest))
                {
                    return;
                }
                if (response.TimeoutSeconds is null || CanChooseExecutable != (response.DockerCliPath is not null))
                {
                    SetProtocolError("GetSettings returned unexpected settings fields.");
                    SetLoadState(DockerSettingsLoadState.Error);
                    return;
                }
                if (!ValidateImageSnapshot(response, "GetSettings"))
                {
                    SetLoadState(DockerSettingsLoadState.Error);
                    return;
                }

                if (settingsRevision == _settingsRevision)
                {
                    ApplyTimeoutSeconds(response.TimeoutSeconds, timeoutRevision);
                    if (response.DockerCliPath is { } path) ApplyDockerCliPath(path, pathRevision);
                }
                if (_requests.IsCurrent(imageRequest))
                {
                    ApplyImages(response, expectedSelectionRevision: selectionRevision);
                }
                ClearRuntimeError();
                if (LoadState == DockerSettingsLoadState.Loading)
                {
                    StatusText = string.Empty;
                }
                SetLoadState(DockerSettingsLoadState.Ready);
            }).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(settingsRequest);
            _requests.Complete(imageRequest);
        }
    }

    private void ApplyTimeoutSeconds(string value, long expectedRevision)
    {
        if (_disposed || expectedRevision != _timeoutRevision)
        {
            return;
        }

        _suppressRevisionTracking = true;
        try
        {
            TimeoutSeconds = value;
        }
        finally
        {
            _suppressRevisionTracking = false;
        }
    }

    private void ApplyDockerCliPath(string value, long expectedRevision)
    {
        if (_disposed || expectedRevision != _dockerCliPathRevision)
        {
            return;
        }

        _suppressRevisionTracking = true;
        try
        {
            DockerCliPath = value;
        }
        finally
        {
            _suppressRevisionTracking = false;
        }
    }

    private void AdvanceSettingsAuthority()
    {
        _settingsRevision++;
        _timeoutRevision++;
        _dockerCliPathRevision++;
        _requests.Invalidate(FullSettingsChannel);
    }

    private bool CanRunBusyCommand() => CanMutate;

    private async Task WatchImagesAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await foreach (var version in _presentationClient.WatchImagesAsync(token).ConfigureAwait(false))
                {
                    if (!await ReloadImagesAsync(version, token).ConfigureAwait(false)) break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }
            catch (SunderRpcException error)
            {
                _logger?.LogWarning("Docker image subscription interrupted: {Code}", error.Error.Code);
            }
            // Reattach to the current snapshot. A lost response never repeats a mutation.
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        }
    }

    private async Task<bool> ReloadImagesAsync(Guid version, CancellationToken token)
    {
        // A notification can arrive before the initiating command returns. Never
        // supersede a user request or apply an older read over its response.
        while (!token.IsCancellationRequested)
        {
            await _requests.WhenIdle.WaitAsync(token).ConfigureAwait(false);
            long sequence = 0;
            var current = false;
            await InvokePresentationAsync(() =>
            {
                current = _imageVersion == version;
                sequence = _imageSequence;
            }).ConfigureAwait(false);
            if (current) return true;

            bool CanApply() => _imageSequence == sequence && _requests.WhenIdle.IsCompleted;
            var response = await RunOperationAsync(
                "GetSettings", ReadSettingsAsync,
                token, showBusy: false, CanApply).ConfigureAwait(false);
            var superseded = false;
            await InvokePresentationAsync(() =>
            {
                superseded = !CanApply();
                if (!superseded && response is not null && ValidateImageSnapshot(response, "GetSettings"))
                    ApplyImages(response, SelectedImage?.ImageReference);
            }).ConfigureAwait(false);
            if (!superseded) return response is not null;
        }
        return false;
    }

    private void ApplyImages(
        DockerExecutionOperationResponse response,
        string? selectedImageReference = null,
        long? expectedSelectionRevision = null)
    {
        if (_disposed)
        {
            return;
        }

        var currentSelectionReference = SelectedImage?.ImageReference;
        var activePulls = response.Pulls?.ToDictionary(pull => pull.ImageReference, StringComparer.OrdinalIgnoreCase);
        var desired = response.Images!;
        var desiredReferences = desired.Select(image => image.ImageReference)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = Images.Count - 1; index >= 0; index--)
        {
            if (!desiredReferences.Contains(Images[index].ImageReference))
            {
                Images.RemoveAt(index);
            }
        }
        for (var index = 0; index < desired.Count; index++)
        {
            var image = desired[index];
            var pull = activePulls?.GetValueOrDefault(image.ImageReference);
            var existing = Images.FirstOrDefault(row => string.Equals(
                row.ImageReference,
                image.ImageReference,
                StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                Images.Insert(index, new DockerImageRowViewModel(image, pull));
            }
            else
            {
                existing.Apply(image, pull);
                var existingIndex = Images.IndexOf(existing);
                if (existingIndex != index)
                {
                    Images.Move(existingIndex, index);
                }
            }
        }

        var selectionReference = expectedSelectionRevision is not null
                                 && expectedSelectionRevision != _selectionRevision
            ? currentSelectionReference
            : selectedImageReference;
        _suppressRevisionTracking = true;
        try
        {
            SelectedImage = !string.IsNullOrWhiteSpace(selectionReference)
                ? Images.FirstOrDefault(image => string.Equals(
                      image.ImageReference,
                      selectionReference,
                      StringComparison.OrdinalIgnoreCase)) ?? Images.FirstOrDefault()
                : Images.FirstOrDefault();
        }
        finally
        {
            _suppressRevisionTracking = false;
        }
        _imageVersion = response.ImageVersion;
        _catalogRevision = response.CatalogRevision!.Value;
        _imageSequence++;
        OnPropertyChanged(nameof(HasImages));
        NotifySelectedImageCommands();
    }

    private Task ReportBackgroundTaskFailureAsync(Exception exception, CancellationToken token)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        _logger?.LogError(
            exception,
            "Docker presentation background task failed. CorrelationId: {CorrelationId}",
            correlationId);
        return _disposed
            ? Task.CompletedTask
            : _uiDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                RuntimeErrorCode = "docker.presentation.background-task-failed";
                RuntimeCorrelationId = correlationId;
                StatusText = FormatError(
                    "Docker presentation background task failed.",
                    "docker.presentation.background-task-failed",
                    correlationId);
            }, token);
    }

    private void NotifySelectedImageCommands()
    {
        DeleteSelectedImageCommand.NotifyCanExecuteChanged();
        PullSelectedImageCommand.NotifyCanExecuteChanged();
        CancelPullCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanCancelPull));
        RefreshSelectedImageCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUseSelectedImage));
        OnPropertyChanged(nameof(CanPullSelectedImage));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _busyGeneration++;
        _lifetime.Cancel();
        _requests.Dispose();
        _tasks.Dispose();
        _lifetime.Dispose();
    }

}

public enum DockerSettingsLoadState
{
    Uninitialized = 0,
    Loading = 1,
    Ready = 2,
    Error = 3,
}

public sealed partial class DockerImageRowViewModel : ObservableObject
{
    public DockerImageRowViewModel(DockerImageDefinition image, DockerImagePull? pull = null)
    {
        ImageReference = image.ImageReference;
        Apply(image, pull);
    }

    public string ImageReference { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDateText))]
    private string _dateText = string.Empty;

    public bool HasDateText => !string.IsNullOrWhiteSpace(DateText);

    public string StatusText => Status switch
    {
        DockerImageStatus.Ready => "Ready",
        DockerImageStatus.Pulling when Pull is { Cancelling: true } => "Cancelling",
        DockerImageStatus.Pulling when Pull is { Queued: true } => "Queued",
        DockerImageStatus.Pulling => "Pulling",
        DockerImageStatus.Failed => "Failed",
        DockerImageStatus.NeedsAttention => "Needs attention",
        _ => "Not pulled",
    };

    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private DockerImageStatus _status;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string _errorMessage = string.Empty;

    internal DockerImagePull? Pull { get; private set; }

    internal void Apply(DockerImageDefinition image, DockerImagePull? pull)
    {
        if (!string.Equals(ImageReference, image.ImageReference, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Cannot reconcile Docker image rows with different references.");
        }

        if (Pull != pull)
        {
            Pull = pull;
            OnPropertyChanged(nameof(StatusText));
        }
        Status = pull is null ? image.Status : DockerImageStatus.Pulling;
        ErrorMessage = Status is DockerImageStatus.Failed or DockerImageStatus.NeedsAttention
            ? image.LastMessage ?? string.Empty
            : string.Empty;
        DateText = image.LastPulledAtUtc is null
            ? string.Empty
            : $"Pulled {image.LastPulledAtUtc.Value.LocalDateTime:g}";
    }

}
