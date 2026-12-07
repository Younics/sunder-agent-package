namespace Sunder.Package.Agent.Mcp.Services;

public sealed class McpSettingsEditorService(McpServerCatalogService catalog)
{
    internal IReadOnlyList<McpCatalogDiagnostic> Diagnostics => catalog.LastDiagnostics;

    internal event Action? ServersChanged
    {
        add => catalog.ServersChanged += value;
        remove => catalog.ServersChanged -= value;
    }

    internal Task<IReadOnlyList<ConfiguredMcpServerRecord>> ListAsync(CancellationToken cancellationToken = default)
        => catalog.ListServersAsync(cancellationToken);

    internal Task<Runtime.McpEditorDocument> LoadDocumentAsync(string serverId, CancellationToken cancellationToken)
        => catalog.GetEditorDocumentAsync(serverId, cancellationToken);

    internal Task<Runtime.McpEditorDocument> SaveAsync(ParsedMcpServerConfiguration parsed, CancellationToken cancellationToken)
        => catalog.SaveEditorServerAsync(parsed, cancellationToken);

    internal Task DeleteAsync(string serverId, CancellationToken cancellationToken = default)
        => catalog.DeleteServerAsync(serverId, cancellationToken);
}
