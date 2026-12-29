using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Shared.Importing;

namespace Sunder.Package.Agent.Mcp.Runtime;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal interface IMcpManagementGateway
{
    bool IsPaired => false;
    Task WaitForInitialCatalogAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    event Action? ServersChanged;
    event Action? StatusChanged;
    IReadOnlyList<McpCatalogDiagnostic> Diagnostics { get; }
    Task<IReadOnlyList<McpServerSummary>> ListAsync(CancellationToken cancellationToken = default);
    Task<McpEditorDocument> LoadDocumentAsync(string serverId, CancellationToken cancellationToken = default);
    Task<McpEditorDocument> SaveAsync(ParsedMcpServerConfiguration parsed, CancellationToken cancellationToken = default);
    Task DeleteAsync(string serverId, CancellationToken cancellationToken = default);
    Task DeleteReviewedAsync(ConfiguredMcpServerRecord server, CancellationToken cancellationToken)
        => DeleteAsync(server.ServerId, cancellationToken);
    Task<McpConfigurationImportResult> InitializeAsync(CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewCommonAsync(CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewFileAsync(string filePath, CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewDraftsAsync(byte[] document, CancellationToken cancellationToken)
        => throw new NotSupportedException("This connection does not support draft imports.");
    Task<McpConfigurationImportResult> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default);
    Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default);
    Task<McpConnectionPresentation> DiscoverAsync(ConfiguredMcpServerRecord server, bool reconnect, CancellationToken cancellationToken);
    Task<McpConnectionPresentation> DisconnectAsync(string serverId, CancellationToken cancellationToken = default);
    Task<McpConnectionPresentation> GetPresentationAsync(ConfiguredMcpServerRecord server, CancellationToken cancellationToken = default);
    Task AuthorizeAsync(ConfiguredMcpServerRecord server, CancellationToken cancellationToken);
    Task<McpConnectionPresentation> ClearAuthorizationAsync(ConfiguredMcpServerRecord server, CancellationToken cancellationToken);
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpServerSummary(ConfiguredMcpServerRecord Server, McpConnectionStatusKind Kind);

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpDraftKey(string ServerId, McpServerRevision Revision)
{
    internal const string Source = "paired-draft";
    internal static McpDraftKey Of(ConfiguredMcpServerRecord server) => new(server.ServerId, McpServerRevision.Of(server)!);
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpDraftEdit(string Name, string Text, McpDraftKey? Existing);

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpEditorDocument(string Text, ConfiguredMcpServerRecord Server, string[] SavedHeaders, string[] SavedEnvironment);

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpProjection(
    IReadOnlyList<McpServerSummary>? Servers = null,
    IReadOnlyList<McpCatalogDiagnostic>? Diagnostics = null,
    McpEditorDocument? Document = null,
    McpConnectionPresentation? Presentation = null,
    McpConfigurationImportResult? ImportResult = null,
    IReadOnlyList<string>? ToolNames = null,
    ImportPreview? Preview = null);

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal enum McpChangeKind
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("servers")] Servers,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("status")] Status,
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpChanged(McpChangeKind Kind);
