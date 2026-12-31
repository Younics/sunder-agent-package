using CommunityToolkit.Mvvm.Input;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Execution.Docker;

public sealed partial class DockerExecutionSettingsViewModel
{
    [RelayCommand(CanExecute = nameof(IsError))]
    private async Task RetryInitializationAsync()
        => await InitializeAsync();

    [RelayCommand(CanExecute = nameof(CanAddImage))]
    private async Task AddImageAsync()
    {
        if (!CanAddImage)
        {
            return;
        }
        var imageReference = NewImageReference.Trim();
        var fieldRevision = _newImageReferenceRevision;
        var selectionRevision = _selectionRevision;
        var request = _requests.Begin(ImageListChannel, _lifetime.Token);
        try
        {
            var response = await RunOperationAsync("AddImage",
                token => ReadCatalogAsync(_presentationClient.AddImageAsync(imageReference, token), token),
                request.CancellationToken,
                showBusy: true,
                () => _requests.IsCurrent(request)).ConfigureAwait(false);
            if (response is null)
            {
                return;
            }

            await InvokePresentationAsync(() =>
            {
                if (!_requests.IsCurrent(request)
                    || !ValidateImageSnapshot(response, "AddImage"))
                {
                    return;
                }
                if (fieldRevision == _newImageReferenceRevision)
                {
                    NewImageReference = string.Empty;
                }
                ApplyImages(response, imageReference, selectionRevision);
                ClearRuntimeError();
                StatusText = response.Message ?? "Docker image added.";
            }).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseSelectedImage))]
    private async Task DeleteSelectedImageAsync()
    {
        if (!CanUseSelectedImage || SelectedImage is null)
        {
            return;
        }

        var imageReference = SelectedImage.ImageReference;
        var selectionRevision = _selectionRevision;
        var request = _requests.Begin(ImageListChannel, _lifetime.Token);
        try
        {
            var response = await RunOperationAsync("DeleteImage",
                token => ReadCatalogAsync(_presentationClient.DeleteImageAsync(imageReference, token), token),
                request.CancellationToken,
                showBusy: true,
                () => _requests.IsCurrent(request)).ConfigureAwait(false);
            if (response is null)
            {
                return;
            }

            await InvokePresentationAsync(() =>
            {
                if (!_requests.IsCurrent(request)
                    || !ValidateImageSnapshot(response, "DeleteImage"))
                {
                    return;
                }
                ApplyImages(response, expectedSelectionRevision: selectionRevision);
                ClearRuntimeError();
                StatusText = response.Message ?? $"Deleted Docker image '{imageReference}'.";
            }).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    [RelayCommand(CanExecute = nameof(CanPullSelectedImage))]
    private Task PullSelectedImageAsync()
        => CanPullSelectedImage && SelectedImage is { } selected
            ? ChangePullAsync("StartPull", token => _presentationClient.StartPullAsync(selected.ImageReference, token))
            : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanCancelPull))]
    private Task CancelPullAsync()
        => CanCancelPull && SelectedImage?.Pull is { } pull
            ? ChangePullAsync("CancelPull", token => _presentationClient.CancelPullAsync(pull.Id, token))
            : Task.CompletedTask;

    private async Task ChangePullAsync(string operation, Func<CancellationToken, ValueTask<SunderContent>> invoke)
    {
        var request = _requests.Begin(ImageListChannel, _lifetime.Token);
        try
        {
            var response = await RunOperationAsync(operation, token => ReadCatalogAsync(invoke(token), token),
                request.CancellationToken, showBusy: true, () => _requests.IsCurrent(request)).ConfigureAwait(false);
            if (response is null) return;
            await InvokePresentationAsync(() =>
            {
                if (!_requests.IsCurrent(request) || !ValidateImageSnapshot(response, operation)) return;
                ApplyImages(response, SelectedImage?.ImageReference);
                ClearRuntimeError();
                StatusText = response.Message ?? string.Empty;
            }).ConfigureAwait(false);
        }
        finally { _requests.Complete(request); }
    }

    [RelayCommand(CanExecute = nameof(CanUseSelectedImage))]
    private async Task RefreshSelectedImageAsync()
    {
        if (!CanUseSelectedImage || SelectedImage is null)
        {
            return;
        }

        var selected = SelectedImage;
        var selectionRevision = _selectionRevision;
        var request = _requests.Begin(ImageListChannel, _lifetime.Token);
        try
        {
            var response = await RunOperationAsync("RefreshImage",
                token => ReadCatalogAsync(_presentationClient.RefreshImageAsync(selected.ImageReference, token), token),
                request.CancellationToken,
                showBusy: true,
                () => _requests.IsCurrent(request)).ConfigureAwait(false);
            if (response is null)
            {
                return;
            }

            await InvokePresentationAsync(() =>
            {
                if (!_requests.IsCurrent(request)
                    || !ValidateImageSnapshot(response, "RefreshImage"))
                {
                    return;
                }
                ApplyImages(response, selected.ImageReference, selectionRevision);
                ClearRuntimeError();
                StatusText = response.Message ?? $"Refreshed Docker image '{selected.ImageReference}'.";
            }).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunBusyCommand))]
    private async Task RefreshAllImagesAsync()
    {
        if (!CanMutate)
        {
            return;
        }
        var selectionRevision = _selectionRevision;
        var selectedReference = SelectedImage?.ImageReference;
        var request = _requests.Begin(ImageListChannel, _lifetime.Token);
        try
        {
            var response = await RunOperationAsync(
                "RefreshImages", token => ReadCatalogAsync(_presentationClient.RefreshImagesAsync(token), token),
                request.CancellationToken,
                showBusy: true,
                () => _requests.IsCurrent(request)).ConfigureAwait(false);
            if (response is null)
            {
                return;
            }

            await InvokePresentationAsync(() =>
            {
                if (!_requests.IsCurrent(request)
                    || !ValidateImageSnapshot(response, "RefreshImages"))
                {
                    return;
                }
                ApplyImages(response, selectedReference, selectionRevision);
                ClearRuntimeError();
                StatusText = response.Message ?? "Docker image status refreshed.";
            }).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunBusyCommand))]
    private async Task SaveSettingsAsync(CancellationToken cancellationToken)
    {
        if (!CanMutate)
        {
            return;
        }
        if (!DockerExecutionPresentationDefaults.TryParseTimeout(
                TimeoutSeconds,
                out var timeoutSeconds))
        {
            StatusText = $"Docker command timeout must be between 1 and {DockerExecutionPresentationDefaults.MaximumTimeoutSeconds} seconds.";
            return;
        }

        var timeoutRevision = _timeoutRevision;
        var pathRevision = _dockerCliPathRevision;
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        var dockerCliPath = CanChooseExecutable ? DockerCliPath.Trim() : null;
        var response = await RunOperationAsync("SaveSettings",
            token => dockerCliPath is null
                ? _presentationClient.SaveTimeoutAsync(timeoutSeconds.ToString(), token)
                : _presentationClient.SaveSettingsAsync(timeoutSeconds.ToString(), dockerCliPath, token),
            linkedCancellation.Token,
            showBusy: true).ConfigureAwait(false);
        if (response is null)
        {
            return;
        }

        await InvokePresentationAsync(() =>
        {
            if (response.TimeoutSeconds is null || CanChooseExecutable != (response.DockerCliPath is not null))
            {
                SetProtocolError("SaveSettings returned unexpected settings fields.");
                return;
            }

            ApplyTimeoutSeconds(response.TimeoutSeconds, timeoutRevision);
            if (response.DockerCliPath is { } path) ApplyDockerCliPath(path, pathRevision);
            AdvanceSettingsAuthority();
            ClearRuntimeError();
            StatusText = response.Message ?? "Docker execution settings saved.";
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanRunBusyCommand))]
    private async Task TestDockerAsync(CancellationToken cancellationToken)
    {
        if (!CanMutate)
        {
            return;
        }
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        var response = await RunOperationAsync(
            "TestDocker", _presentationClient.TestDockerAsync,
            linkedCancellation.Token,
            showBusy: true).ConfigureAwait(false);
        if (response is not null)
        {
            await InvokePresentationAsync(() =>
            {
                ClearRuntimeError();
                StatusText = response.Message
                    ?? (response.Success ? "Docker is available." : "Docker is unavailable.");
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ClearDockerCliPath()
    {
        if (CanMutate && CanChooseExecutable)
        {
            DockerCliPath = string.Empty;
        }
    }

    internal bool ApplySelectedDockerCliPath(string path)
    {
        if (!CanChooseExecutable || !IsReady || _disposed || path.Length is 0 or > 1024 || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        DockerCliPath = path;
        return true;
    }
}
