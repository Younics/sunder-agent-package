using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.Mcp;

public sealed partial class AgentMcpSettingsViewModel
{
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
