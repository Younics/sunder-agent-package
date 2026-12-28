using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentChatViewModel
{
    public ObservableCollection<AgentPendingAttachmentViewModel> PendingAttachments
        => _composer.Attachments;

    public bool HasPendingAttachments => PendingAttachments.Count > 0;
    public bool SupportsAttachments => _attachmentService?.SupportsAttachments == true;

    // Returning to the same session must not restore an old picker or read.
    private long _attachmentRevision;
    internal (Guid? Session, long Revision) AttachmentTarget => (SelectedSession?.SessionId, _attachmentRevision);

    public string PendingAttachmentSummaryText => PendingAttachments.Count == 1
        ? "1 file attached"
        : $"{PendingAttachments.Count} files attached";

    [ObservableProperty]
    private bool _isComposerDropTargetActive;

    [ObservableProperty]
    private bool _isAttachmentPreviewVisible;

    [ObservableProperty]
    private Bitmap? _attachmentPreviewImage;

    [ObservableProperty]
    private string _attachmentPreviewTitle = string.Empty;

    public bool HasAttachmentPreviewImage => AttachmentPreviewImage is not null;

    partial void OnAttachmentPreviewImageChanged(Bitmap? value)
        => OnPropertyChanged(nameof(HasAttachmentPreviewImage));

    public Task AddAttachmentPathsAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
        => AddFilesAsync(paths.Where(path => !string.IsNullOrWhiteSpace(path)),
            (path, token) => _attachmentService!.LoadUploadRequestFromFileAsync(path, token), cancellationToken);

    internal async Task AddFilesAsync<T>(IEnumerable<T> files,
        Func<T, CancellationToken, Task<AgentAttachmentUploadRequest>> load, CancellationToken cancellationToken)
    {
        var target = AttachmentTarget;
        bool IsCurrent() => !_disposed && AttachmentTarget == target;
        foreach (var file in files)
        {
            try
            {
                Task<AgentAttachmentUploadRequest>? read = null;
                await _uiDispatcher.InvokeAsync(() =>
                {
                    if (IsCurrent() && CanAcceptAttachments() && HasAttachmentSpace())
                        read = load(file, cancellationToken);
                }, cancellationToken);
                if (read is null) return;
                var upload = await read;
                await _uiDispatcher.InvokeAsync(() =>
                {
                    if (IsCurrent() && CanAcceptAttachments()) TryAddAttachmentUpload(upload);
                }, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                await _uiDispatcher.InvokeAsync(() => { if (IsCurrent()) SetAttachmentStatus(ex.Message); }, cancellationToken);
            }
        }
    }

    public Task AddAttachmentUploadsAsync(IReadOnlyList<AgentAttachmentUploadRequest> uploads)
    {
        if (!CanAcceptAttachments())
        {
            return Task.CompletedTask;
        }

        foreach (var upload in uploads)
        {
            if (!TryAddAttachmentUpload(upload))
            {
                return Task.CompletedTask;
            }
        }

        return Task.CompletedTask;
    }

    private bool CanAcceptAttachments()
    {
        if (!SupportsAttachments)
        {
            SetAttachmentStatus("Attachment transfer is unavailable on this connection.");
            return false;
        }

        if (SelectedSession is null)
        {
            SetAttachmentStatus("Create or select a session before attaching files.");
            return false;
        }

        if (!IsSelectedSessionRunInactive)
        {
            SetAttachmentStatus("Wait for the current run to finish before attaching files.");
            return false;
        }

        return true;
    }

    private bool HasAttachmentSpace()
    {
        if (PendingAttachments.Count < AgentAttachmentUploadRules.MaxAttachmentsPerMessage) return true;
        SetAttachmentStatus($"A message can include at most {AgentAttachmentUploadRules.MaxAttachmentsPerMessage} attachments.");
        return false;
    }

    private bool TryAddAttachmentUpload(AgentAttachmentUploadRequest upload)
    {
        if (!HasAttachmentSpace()) return false;
        try
        {
            var info = _attachmentService!.InspectUpload(upload);
            PendingAttachments.Add(new AgentPendingAttachmentViewModel(Guid.NewGuid(), upload, info));
            return true;
        }
        catch (InvalidOperationException ex)
        {
            SetAttachmentStatus(ex.Message);
            return true;
        }
    }

    [RelayCommand]
    private void RemovePendingAttachment(AgentPendingAttachmentViewModel? attachment)
    {
        if (attachment is not null)
        {
            PendingAttachments.Remove(attachment);
        }
    }

    [RelayCommand]
    private void OpenPendingAttachmentPreview(AgentPendingAttachmentViewModel? attachment)
    {
        if (attachment?.IsPreviewable != true)
        {
            return;
        }

        ShowAttachmentPreviewImage(attachment.FileName, attachment.UploadRequest.Content);
    }

    [RelayCommand]
    private Task OpenTranscriptAttachmentPreviewAsync(AgentTranscriptAttachmentViewModel? attachment)
        => RunOperationAsync(
            AttachmentPreviewOperation,
            cancellationToken => OpenTranscriptAttachmentPreviewCoreAsync(attachment, cancellationToken),
            _ => InvokeOnUiThreadAsync(CloseAttachmentPreview));

    private async Task OpenTranscriptAttachmentPreviewCoreAsync(
        AgentTranscriptAttachmentViewModel? attachment,
        CancellationToken cancellationToken)
    {
        if (attachment?.IsPreviewable != true)
        {
            return;
        }

        if (_attachmentService is not { SupportsAttachments: true })
        {
            SetGlobalStatus("Attachment previews are unavailable on this connection.");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] content;
        try
        {
            content = await _attachmentService.ReadAttachmentBytesAsync(attachment.Metadata)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException exception) when (!PresentationExceptionPolicy.IsFatal(exception))
        {
            throw new PresentationOperationException(
                "The attachment content could not be read.",
                exception);
        }
        await InvokeOnUiThreadAsync(() => ShowAttachmentPreviewImage(attachment.FileName, content))
            .ConfigureAwait(false);
    }

    [RelayCommand]
    private void CloseAttachmentPreview()
    {
        IsAttachmentPreviewVisible = false;
        AttachmentPreviewTitle = string.Empty;
        DisposeAttachmentPreviewImage();
    }

    private void ClearPendingAttachments()
    {
        _attachmentRevision++;
        if (PendingAttachments.Count > 0)
        {
            PendingAttachments.Clear();
        }
    }

    private void OnPendingAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(PendingAttachmentSummaryText));
        SendMessageCommand.NotifyCanExecuteChanged();
    }

    private void ShowAttachmentPreviewImage(string fileName, byte[] content)
    {
        Bitmap previewImage;
        try
        {
            using var stream = new MemoryStream(content, writable: false);
            previewImage = new Bitmap(stream);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException or IOException or NotSupportedException)
        {
            SetGlobalStatus($"Unable to preview '{fileName}' as an image.");
            return;
        }

        var oldImage = AttachmentPreviewImage;
        AttachmentPreviewTitle = fileName;
        AttachmentPreviewImage = previewImage;
        IsAttachmentPreviewVisible = true;
        oldImage?.Dispose();
    }

    private void DisposeAttachmentPreviewImage()
    {
        var oldImage = AttachmentPreviewImage;
        AttachmentPreviewImage = null;
        oldImage?.Dispose();
    }

    private void SetAttachmentStatus(string statusText)
    {
        if (SelectedSession is { } selectedSession)
        {
            ApplySessionStatus(selectedSession, statusText);
            return;
        }

        SetGlobalStatus(statusText);
    }
}
