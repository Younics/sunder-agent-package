using Microsoft.Extensions.Logging;
using System.Text;
using Sunder.Generated.Packages.Younics_Ai_Agent_Mcp_Services;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Shared.Importing;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Callbacks;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Mcp.Runtime;

internal sealed partial class McpAppRuntimeGateway :
    IMcpManagementGateway,
    IOwnerStreamAvailability,
    IDisposable,
    IAsyncDisposable
{
    private readonly IManagementService _client;
#if !SUNDER_BROWSER
    private readonly PackageCallbackFlowRunner? _callbackFlow;
#endif
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger<McpAppRuntimeGateway>? _logger;
    private readonly OwnerStreamObserver _observer;
    private readonly Task _observationTask;
    private IReadOnlyList<McpCatalogDiagnostic> _diagnostics = [];
    private int _disposed;
    private int _lifetimeDisposed;

#if !SUNDER_BROWSER
    internal McpAppRuntimeGateway(
        IManagementService client,
        IPackageCallbackClient callbacks,
        ILoggerFactory? loggerFactory = null)
        : this(client, loggerFactory)
    {
        _callbackFlow = new PackageCallbackFlowRunner(callbacks);
        IsPaired = false;
    }
#endif

    internal McpAppRuntimeGateway(IManagementService client, ILoggerFactory? loggerFactory)
    {
        _client = client;
        _logger = loggerFactory?.CreateLogger<McpAppRuntimeGateway>();
        _observer = new OwnerStreamObserver(LogObservationRetry);
        _observationTask = _observer.RunAsync(ObserveChangesOnceAsync, _lifetime.Token);
    }

    public bool IsPaired { get; } = true;
    public event Action? ServersChanged;
    public event Action? StatusChanged;
    public IReadOnlyList<McpCatalogDiagnostic> Diagnostics => _diagnostics;
    public bool IsOwnerStreamAvailable => _observer.IsAvailable;
    public event Action<bool>? OwnerStreamAvailabilityChanged
    {
        add => _observer.AvailabilityChanged += value;
        remove => _observer.AvailabilityChanged -= value;
    }

    internal Task ObservationTask => _observationTask;

    public Task WaitForInitialCatalogAsync(CancellationToken cancellationToken)
        => _observer.WaitForInitialObservationAsync(cancellationToken);

    public async Task<IReadOnlyList<McpServerSummary>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        var result = await McpManagementContent.ReadResponseAsync<McpProjection>(
            IsPaired ? _client.PairedCatalogAsync(cancellationToken) : _client.CatalogAsync(cancellationToken), cancellationToken);
        _diagnostics = result.Diagnostics ?? [];
        return result.Servers ?? [];
    }

    public async Task<McpEditorDocument> LoadDocumentAsync(
        string serverId,
        CancellationToken cancellationToken = default)
        => (await McpManagementContent.ReadResponseAsync<McpProjection>(_client.DocumentAsync(serverId, cancellationToken), cancellationToken)).Document
            ?? throw new InvalidDataException("Runtime returned no MCP editor document.");

    public async Task<McpEditorDocument> SaveAsync(
        ParsedMcpServerConfiguration parsed,
        CancellationToken cancellationToken = default)
    {
        if (IsPaired)
        {
            var edit = new McpDraftEdit(parsed.Server.Name,
                McpConfigurationDocument.BuildEditorText(parsed.Server, parsed.Headers, parsed.EnvironmentVariables),
                parsed.ExpectedRevision is null ? null : new(parsed.Server.ServerId, parsed.ExpectedRevision));
            await using var draft = McpManagementContent.Create(edit, "draft.json");
            return (await McpManagementContent.ReadResponseAsync<McpProjection>(
                _client.SaveDraftAsync(draft, cancellationToken), cancellationToken)).Document
                ?? throw new InvalidDataException("The Host did not return the saved draft.");
        }
        await using var content = McpManagementContent.Create(parsed, "mcp-configuration.json");
        return (await McpManagementContent.ReadResponseAsync<McpProjection>(_client.SaveAsync(content, cancellationToken), cancellationToken)).Document
            ?? throw new InvalidOperationException("The Runtime did not return the saved MCP editor document.");
    }

    public async Task DeleteAsync(string serverId, CancellationToken cancellationToken = default)
        => _ = await McpManagementContent.ReadResponseAsync<McpProjection>(_client.DeleteAsync(serverId, cancellationToken), cancellationToken);

    public async Task DeleteReviewedAsync(ConfiguredMcpServerRecord server, CancellationToken cancellationToken)
    {
        if (!IsPaired)
        {
            await DeleteAsync(server.ServerId, cancellationToken);
            return;
        }
        await using var draft = McpManagementContent.Create(McpDraftKey.Of(server), "draft-key.json");
        await McpManagementContent.ReadResponseAsync<McpProjection>(_client.DeleteDraftAsync(draft, cancellationToken), cancellationToken);
    }

    public async Task<McpConfigurationImportResult> InitializeAsync(
        CancellationToken cancellationToken = default)
        => (await McpManagementContent.ReadResponseAsync<McpProjection>(_client.InitializeAsync(cancellationToken), cancellationToken)).ImportResult!;

    public Task<ImportPreview> PreviewCommonAsync(
        CancellationToken cancellationToken = default)
        => ReadPreviewAsync(_client.PreviewCommonAsync(cancellationToken), cancellationToken);

#if SUNDER_BROWSER
    public Task<ImportPreview> PreviewFileAsync(string filePath, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Choose a file on this device.");
#else
    public async Task<ImportPreview> PreviewFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new InvalidOperationException("Select an existing MCP configuration file.");
        }
        var document = await BoundedImportIO.ReadUtf8FileAsync(
            filePath,
            McpManagementContent.MaxImportBytes,
            cancellationToken).ConfigureAwait(false);
        await using var content = SunderContent.FromBytes(Encoding.UTF8.GetBytes(document), "application/json", Path.GetFileName(filePath));
        return await ReadPreviewAsync(_client.PreviewDocumentAsync(content, cancellationToken), cancellationToken);
    }
#endif

    public async Task<ImportPreview> PreviewDraftsAsync(byte[] document, CancellationToken cancellationToken)
    {
        await using var content = SunderContent.FromBytes(document, "application/json", "server.json");
        return await ReadPreviewAsync(_client.PreviewDraftsAsync(content, cancellationToken), cancellationToken);
    }

    private static async Task<ImportPreview> ReadPreviewAsync(ValueTask<SunderContent> content, CancellationToken token)
        => (await McpManagementContent.ReadResponseAsync<McpProjection>(content, token)).Preview
            ?? throw new InvalidDataException("The MCP runtime returned no import review.");

    public async Task<McpConfigurationImportResult> ApplyImportAsync(
        Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
        => (await McpManagementContent.ReadResponseAsync<McpProjection>(
            IsPaired ? _client.ApplyDraftsAsync(id, indexes, cancellationToken)
                : _client.ApplyImportAsync(id, indexes, cancellationToken), cancellationToken)).ImportResult!;

    public async Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default)
        => await (IsPaired ? _client.DiscardDraftsAsync(id, cancellationToken) : _client.DiscardImportAsync(id, cancellationToken));

    public async Task<McpConnectionPresentation> DiscoverAsync(
        ConfiguredMcpServerRecord server,
        bool reconnect,
        CancellationToken cancellationToken)
    {
        var result = await McpManagementContent.ReadResponseAsync<McpProjection>(
            _client.DiscoverAsync(server.ServerId, reconnect, cancellationToken), cancellationToken);
        // Older Workers only return tool names; an empty list can also mean that discovery failed.
        return result.Presentation ?? await GetPresentationAsync(server, cancellationToken);
    }

    public async Task<McpConnectionPresentation> DisconnectAsync(
        string serverId,
        CancellationToken cancellationToken = default)
        => (await McpManagementContent.ReadResponseAsync<McpProjection>(_client.DisconnectAsync(serverId, cancellationToken), cancellationToken)).Presentation!;

    public async Task<McpConnectionPresentation> GetPresentationAsync(
        ConfiguredMcpServerRecord server,
        CancellationToken cancellationToken = default)
        => (await McpManagementContent.ReadResponseAsync<McpProjection>(_client.PresentationAsync(server.ServerId, cancellationToken), cancellationToken)).Presentation!;

#if SUNDER_BROWSER
    public Task AuthorizeAsync(ConfiguredMcpServerRecord server, CancellationToken cancellationToken)
        => throw new NotSupportedException("Sign in on the Host.");
#else
    public async Task AuthorizeAsync(
        ConfiguredMcpServerRecord server,
        CancellationToken cancellationToken)
    {
        if (_callbackFlow is null) throw new NotSupportedException("Sign in on the Host.");
        await _callbackFlow.RunAsync(
            McpOAuthConstants.HandlerId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [McpOAuthConstants.ServerIdParameter] = server.ServerId,
            },
            "MCP OAuth authorization",
            cancellationToken).ConfigureAwait(false);
        StatusChanged?.Invoke();
    }
#endif

    public async Task<McpConnectionPresentation> ClearAuthorizationAsync(
        ConfiguredMcpServerRecord server,
        CancellationToken cancellationToken)
        => (await McpManagementContent.ReadResponseAsync<McpProjection>(_client.ClearAuthorizationAsync(server.ServerId, cancellationToken), cancellationToken)).Presentation!;

    private async Task ObserveChangesOnceAsync(
        Action markAvailable,
        CancellationToken cancellationToken)
    {
        var connected = false;
        var serversObserved = false;
        await foreach (var change in _client.ChangesAsync(cancellationToken))
        {
            if (!connected)
            {
                connected = true;
                markAvailable();
            }
            switch (change.Kind)
            {
                case McpChangeKind.Servers:
                    ServersChanged?.Invoke();
                    serversObserved = true;
                    break;
                case McpChangeKind.Status:
                    StatusChanged?.Invoke();
                    // The Worker subscribes to both sources, then emits Servers followed by Status.
                    if (serversObserved) _observer.TryCompleteInitialObservation();
                    break;
                default:
                    throw new InvalidDataException("The MCP Runtime returned a malformed change event.");
            }
        }
    }

    private void LogObservationRetry(Exception exception, TimeSpan retryDelay)
        => _logger?.LogWarning(
            "Retrying MCP owner change observation after {RetryDelayMilliseconds} ms ({ExceptionType}).",
            retryDelay.TotalMilliseconds,
            exception.GetType().Name);

    public void Dispose()
    {
        StopObservation();
        DisposeLifetime();
    }

    public async ValueTask DisposeAsync()
    {
        StopObservation();
        try
        {
            await _observationTask.ConfigureAwait(false);
        }
        finally
        {
            DisposeLifetime();
        }
    }

    private void StopObservation()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _observer.TryCompleteInitialObservation();
            _lifetime.Cancel();
        }
    }

    private void DisposeLifetime()
    {
        if (Interlocked.Exchange(ref _lifetimeDisposed, 1) == 0)
        {
            _lifetime.Dispose();
        }
    }
}
