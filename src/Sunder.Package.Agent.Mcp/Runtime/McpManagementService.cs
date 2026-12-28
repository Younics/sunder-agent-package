using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Mcp.Runtime;

[SunderService(Key = "management", ContractId = "younics.ai.agent.mcp.management", ServiceId = "management", IncludeSchemaDialect = true)]
[SunderServiceProvider(ProviderId = "mcp.management")]
[SunderServiceError("mcp.management.failed", Description = "The MCP management request failed.")]
internal sealed partial class McpManagementService(
    McpServerCatalogService catalog,
    McpSettingsEditorService editor,
    McpConfigurationCoordinator configuration,
    McpServerConnectionService connections,
    McpOAuthCoordinator oauth)
{
    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> CatalogAsync(CancellationToken token = default)
        => ProjectAsync(() => CatalogCoreAsync(token));

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> PairedCatalogAsync(CancellationToken token = default)
        => ProjectPairedAsync(async () =>
        {
            var rows = connections.Summarize(await catalog.ListServersAsync(token).ConfigureAwait(false));
            return new(Servers: rows.Select(row => row with
            {
                Server = McpServerCatalogService.PairedSummary(row.Server),
            }).ToArray());
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> SaveDraftAsync(SunderContent draft, CancellationToken token = default)
        => ProjectPairedAsync(async () =>
        {
            RequireDraftSize(draft);
            var edit = await McpManagementContent.ReadRequestAsync<McpDraftEdit>(draft, token).ConfigureAwait(false);
            return new(Document: await catalog.SaveDraftAsync(edit, token).ConfigureAwait(false));
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> DeleteDraftAsync(SunderContent draft, CancellationToken token = default)
        => ProjectPairedAsync(async () =>
        {
            RequireDraftSize(draft);
            var key = await McpManagementContent.ReadRequestAsync<McpDraftKey>(draft, token).ConfigureAwait(false);
            await catalog.DeleteDraftAsync(key, token).ConfigureAwait(false);
            return new();
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> PreviewDraftsAsync(SunderContent document, CancellationToken token = default)
        => ProjectPairedAsync(async () =>
        {
            RequireDraftSize(document);
            return new(Preview: await configuration.Imports.PreviewDraftsAsync(
                ct => McpManagementContent.ReadDocumentAsync(document, ct), token).ConfigureAwait(false));
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> ApplyDraftsAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken token = default)
        => ProjectPairedAsync(async () => new(ImportResult:
            await configuration.Imports.ApplyDraftsAsync(id, indexes, token).ConfigureAwait(false)));

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask DiscardDraftsAsync(Guid id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        configuration.Imports.DiscardDrafts(id);
        return ValueTask.CompletedTask;
    }

    private static void RequireDraftSize(SunderContent content)
    {
        if (content.Length is not (> 0 and <= McpManagementContent.MaxImportBytes))
            throw new McpDraftException("Choose a nonempty MCP document up to 1 MiB.");
    }

    private static async ValueTask<SunderContent> ProjectPairedAsync(Func<Task<McpProjection>> operation)
    {
        try { return McpManagementContent.Create(await operation().ConfigureAwait(false), "mcp-paired.json"); }
        catch (Exception error) when (error is not OperationCanceledException && !PresentationExceptionPolicy.IsFatal(error))
        {
            var message = error switch
            {
                McpDraftException draft => draft.Message,
                McpManagementOperationException or System.Text.Json.JsonException or ArgumentException or InvalidDataException
                    => "Check the server name and configuration, then reopen the server.",
                _ => "The Host could not complete this operation. Check the server list before trying again.",
            };
            throw new SunderRpcException(new(SunderRpcErrorKind.Domain, "mcp.management.failed",
                message));
        }
    }

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> DocumentAsync(string serverId, CancellationToken token = default)
        => ProjectAsync(async () => new McpProjection(
            Document: await editor.LoadDocumentAsync(Require(serverId), token).ConfigureAwait(false)));

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent, Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> PresentationAsync(string serverId, CancellationToken token = default)
        => ProjectAsync(async () => new McpProjection(Presentation: await connections.GetPresentationAsync(await GetServerAsync(serverId, token), token)));

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> InitializeAsync(CancellationToken token = default)
        => ProjectAsync(async () => new McpProjection(ImportResult: await configuration.InitializeAsync(token)));

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> SaveAsync(SunderContent configurationDocument, CancellationToken token = default)
        => ProjectAsync(async () =>
        {
            var parsed = await McpManagementContent.ReadRequestAsync<ParsedMcpServerConfiguration>(configurationDocument, token).ConfigureAwait(false);
            var document = await editor.SaveAsync(parsed, token).ConfigureAwait(false);
            await connections.DisconnectAsync(parsed.Server.ServerId).ConfigureAwait(false);
            return new McpProjection(Document: document);
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> DeleteAsync(string serverId, CancellationToken token = default)
        => ProjectAsync(async () =>
        {
            await editor.DeleteAsync(Require(serverId), token).ConfigureAwait(false);
            await connections.DisconnectAsync(serverId).ConfigureAwait(false);
            return await CatalogCoreAsync(token).ConfigureAwait(false);
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> PreviewCommonAsync(CancellationToken token = default)
        => ProjectAsync(async () => new McpProjection(Preview: await configuration.Imports.PreviewCommonAsync(token)));

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> PreviewDocumentAsync(SunderContent document, CancellationToken token = default)
        => ProjectAsync(async () =>
        {
            if (document.Length > McpManagementContent.MaxImportBytes)
                throw new McpManagementOperationException("The MCP configuration document exceeds the 1 MB import limit.");
            var name = Path.GetFileName(document.FileName?.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(name)) name = "mcp-import.json";
            return new McpProjection(Preview: await configuration.Imports.PreviewDocumentAsync(
                name, ct => McpManagementContent.ReadDocumentAsync(document, ct), token).ConfigureAwait(false));
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken token = default)
        => ProjectAsync(async () => new McpProjection(ImportResult:
            await configuration.Imports.ApplyImportAsync(id, indexes, token).ConfigureAwait(false)));

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public ValueTask DiscardImportAsync(Guid id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        configuration.Imports.DiscardImport(id);
        return ValueTask.CompletedTask;
    }

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> DiscoverAsync(string serverId, bool reconnect, CancellationToken token = default)
        => ProjectAsync(async () =>
        {
            var server = await GetServerAsync(serverId, token).ConfigureAwait(false);
            var tools = await connections.DiscoverAsync(server, reconnect, token).ConfigureAwait(false);
            return new McpProjection(
                Presentation: await connections.GetPresentationAsync(server, token).ConfigureAwait(false),
                ToolNames: tools.Select(tool => tool.Name).ToArray());
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> DisconnectAsync(string serverId, CancellationToken token = default)
        => ProjectAsync(async () =>
        {
            var server = await GetServerAsync(serverId, token).ConfigureAwait(false);
            await connections.DisconnectAsync(server.ServerId).ConfigureAwait(false);
            return new McpProjection(Presentation: await connections.GetPresentationAsync(server, token).ConfigureAwait(false));
        });

    [SunderMethod(Errors = ["mcp.management.failed"])]
    public ValueTask<SunderContent> ClearAuthorizationAsync(string serverId, CancellationToken token = default)
        => ProjectAsync(async () =>
        {
            var server = await GetServerAsync(serverId, token).ConfigureAwait(false);
            await oauth.ClearAsync(server, token).ConfigureAwait(false);
            return new McpProjection(Presentation: await connections.GetPresentationAsync(server, token).ConfigureAwait(false));
        });

    [SunderMethod(Idempotency = SunderServiceIdempotency.Idempotent)]
    public async IAsyncEnumerable<McpChanged> ChangesAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var invalidations = new McpChangeQueue();
        void ServersChanged() => invalidations.Publish(McpChangeKind.Servers);
        void StatusChanged() => invalidations.Publish(McpChangeKind.Status);
        editor.ServersChanged += ServersChanged;
        connections.StatusChanged += StatusChanged;
        try
        {
            ServersChanged();
            StatusChanged();
            await foreach (var change in invalidations.ReadAllAsync(token).ConfigureAwait(false)) yield return change;
        }
        finally
        {
            editor.ServersChanged -= ServersChanged;
            connections.StatusChanged -= StatusChanged;
            invalidations.Complete();
        }
    }

    private static async ValueTask<SunderContent> ProjectAsync(Func<Task<McpProjection>> operation)
    {
        try { return McpManagementContent.Create(await operation().ConfigureAwait(false), "mcp-projection.json"); }
        catch (McpManagementOperationException error)
        { throw new SunderRpcException(new(SunderRpcErrorKind.Domain, "mcp.management.failed", error.Message)); }
    }

    private async Task<McpProjection> CatalogCoreAsync(CancellationToken token)
        => new(Servers: connections.Summarize(await editor.ListAsync(token).ConfigureAwait(false)), Diagnostics: editor.Diagnostics);

    private async Task<ConfiguredMcpServerRecord> GetServerAsync(string? serverId, CancellationToken token)
        => await catalog.GetServerAsync(Require(serverId), token).ConfigureAwait(false)
            ?? throw new McpManagementOperationException("The selected MCP server was not found.");

    private static string Require(string? value)
        => string.IsNullOrWhiteSpace(value) ? throw new McpManagementOperationException("An MCP server id is required.") : value;
}

internal sealed class McpChangeQueue
{
    private const int Servers = 1;
    private const int Status = 2;
    private int _pending;
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, SingleWriter = false });
    public void Publish(McpChangeKind kind)
    {
        Interlocked.Or(ref _pending, kind == McpChangeKind.Servers ? Servers : Status);
        _signals.Writer.TryWrite(true);
    }
    public async IAsyncEnumerable<McpChanged> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var _ in _signals.Reader.ReadAllAsync(cancellationToken))
        {
            var pending = Interlocked.Exchange(ref _pending, 0);
            if ((pending & Servers) != 0) yield return new(McpChangeKind.Servers);
            if ((pending & Status) != 0) yield return new(McpChangeKind.Status);
        }
    }
    public void Complete() => _signals.Writer.TryComplete();
}
