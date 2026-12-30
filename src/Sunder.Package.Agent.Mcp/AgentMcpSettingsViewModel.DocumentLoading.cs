using Avalonia.Platform.Storage;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.Mcp;

public sealed partial class AgentMcpSettingsViewModel
{
    internal async Task ImportPickedFileAsync(Func<Task<IReadOnlyList<IStorageFile>>> pick, CancellationToken lifetime,
        Func<bool>? stillAttached = null)
    {
        if (_disposed || !IsPaired || !CanImport) return;
        var intent = IntentRevision;
        var revision = ++_pickerRevision;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, lifetime);
        var token = linked.Token;
        bool Current() => !token.IsCancellationRequested && revision == _pickerRevision && intent == IntentRevision
            && CanImport && stillAttached?.Invoke() != false;
        try
        {
            if (!Current()) return;
            var files = await pick();
            try
            {
                if (!Current() || files.Count == 0) return;
                if (files.Count != 1) throw new InvalidDataException();
                await using var stream = await files[0].OpenReadAsync();
                if (!Current()) return;
                var document = await ReadPickedDocumentAsync(stream, token);
                if (Current()) await _operations.ImportDraftsAsync(document);
            }
            finally
            {
                foreach (var file in files) file.Dispose();
            }
        }
        catch (OperationCanceledException error) when (!PresentationExceptionPolicy.IsFatal(error)) { }
        catch (Exception error) when (!PresentationExceptionPolicy.IsFatal(error))
        {
            // Picker errors may include the selected file's full name or local path.
            if (Current()) PresentNotice("Choose a readable JSON or JSONC file up to 1 MiB.", McpStatusKind.Error);
        }
    }

    internal static async Task<byte[]> ReadPickedDocumentAsync(Stream stream, CancellationToken token)
    {
        const int limit = McpManagementContent.MaxImportBytes;
        var bytes = new byte[limit + 1];
        var length = 0;
        while (length <= limit)
        {
            token.ThrowIfCancellationRequested();
            var count = await stream.ReadAsync(bytes.AsMemory(length, Math.Min(64 * 1024, bytes.Length - length)), token);
            if (count == 0) break;
            length += count;
        }
        token.ThrowIfCancellationRequested();
        if (length is 0 or > limit) throw new InvalidDataException();
        return bytes[..length];
    }

    private void RefreshSelectedDocument(McpServerRow selected)
    {
        var sameServer = string.Equals(LoadedDocument?.Server.ServerId, selected.ServerId, StringComparison.OrdinalIgnoreCase);
        if (!sameServer && !_suppressDocumentLoad)
        {
            IsConfigurationExpanded = false;
            ApplyEditorDocument(selected.Server.Name, string.Empty, null);
        }
        if (!SameCatalogVersion(LoadedDocument?.Server, selected.Server)) RefreshConnectionStatus(null);
        UpdateSelectedStatus();
        if (IsRuntimeAvailable) RefreshConnectionStatus(selected.Server);
        if (_suppressDocumentLoad)
        {
            var ticket = _listDetail.BeginDetailLoad(_lifetimeCancellation.Token);
            _listDetail.TrySetDetailReady(ticket);
            _currentDocumentLoad = Task.CompletedTask;
        }
        else if (IsHostManaged || !sameServer || !HasUnsavedChanges)
        {
            _currentDocumentLoad = LoadSelectedServerAsync(selected.Server, _lifetimeCancellation.Token);
        }
        else if (IsPaired && !SameCatalogVersion(LoadedDocument?.Server, selected.Server) && PendingSubmission is null)
        {
            PresentNotice("This draft changed on another device. Copy your edits and reopen the server.", McpStatusKind.Warning);
        }
    }

    private Task LoadSelectedServerAsync(
        ConfiguredMcpServerRecord server,
        CancellationToken cancellationToken)
    {
        var ticket = _listDetail.BeginDetailLoad(cancellationToken);
        var editRevision = _editorRevision;
        return LoadSelectedServerCoreAsync(server, ticket, editRevision);
    }

    private async Task LoadSelectedServerCoreAsync(
        ConfiguredMcpServerRecord server,
        AdaptiveDetailTicket<string> ticket,
        long editRevision)
    {
        try
        {
            var document = IsPaired
                ? new McpEditorDocument(server.SourceKind == McpDraftKey.Source
                    ? McpConfigurationDocument.BuildRedactedEditorText(server) : string.Empty,
                    server, server.HeaderNames, [])
                : await _gateway.LoadDocumentAsync(
                    server.ServerId,
                    ticket.Request.CancellationToken)
                .WaitAsync(ticket.Request.CancellationToken)
                .ConfigureAwait(false);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_listDetail.IsCurrentDetail(ticket))
                {
                    return;
                }

                if (!SameCatalogVersion(document.Server, server))
                {
                    _listDetail.TryCancelDetailLoad(ticket);
                    _ = RefreshCatalogAsync();
                    return;
                }
                if (_editorRevision == editRevision)
                {
                    ApplyEditorDocument(document.Server.Name, document.Text, document);
                }

                _listDetail.TrySetDetailReady(ticket);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ticket.Request.CancellationToken.IsCancellationRequested)
        {
            await _uiDispatcher.InvokeAsync(() =>
                _listDetail.TryCancelDetailLoad(ticket)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_listDetail.TrySetDetailError(ticket, ex))
                {
                    PresentNotice(ex.Message, McpStatusKind.Error);
                }
            }).ConfigureAwait(false);
        }
    }
}
