using Sunder.Package.Agent.Tools.Web.Services;

namespace Sunder.Package.Agent.Tools.Web.Backends;

public sealed class ParallelWebSearchBackend : IWebSearchBackend, IDisposable
{
    private static readonly Uri Endpoint = new("https://search.parallel.ai/mcp");
    private readonly WebToolsSettingsService _settings;
    private readonly HttpClient _httpClient;
    private readonly bool _disposeHttpClient;
    private readonly WebSearchMcpSessions _sessions = new();

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ParallelWebSearchBackend(WebToolsSettingsService settings)
        : this(settings, WebSearchHttpClient.CreateClient())
    {
        _disposeHttpClient = true;
    }

    public ParallelWebSearchBackend(WebToolsSettingsService settings, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(httpClient);
        _settings = settings;
        _httpClient = httpClient;
    }

    public string BackendId => "parallel";

    public async Task<WebSearchBackendResult> SearchAsync(
        string query, int maxResults, Guid? sessionId, CancellationToken cancellationToken = default)
        => await SearchAsync(query, maxResults, sessionId,
            await _settings.GetParallelApiKeyAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);

    public async Task<WebSearchBackendResult> SearchAsync(
        string query, int maxResults, Guid? sessionId, string? apiKey, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // The conversation id is host-owned and stable across calls, not regenerated to reset quotas.
            var arguments = new Dictionary<string, object>
            {
                ["objective"] = query,
                ["search_queries"] = new[] { query },
            };
            if (sessionId is { } id)
            {
                arguments["session_id"] = id.ToString("N");
            }
            var response = await new WebSearchMcpClient(_httpClient, Endpoint,
                ExaWebSearchBackend.MaximumRawResponseBytes, BackendId, "web_search", _sessions.For(sessionId, apiKey), apiKey)
                .CallAsync(arguments, timeout.Token).ConfigureAwait(false);
            return StructuredWebSearchResults.Normalize(BackendId, query, maxResults,
                StructuredWebSearchResults.Property(response.StructuredContent, "results"), "excerpts");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Parallel did not respond within 30 seconds.");
        }
    }

    public void Dispose()
    {
        if (_disposeHttpClient) _httpClient.Dispose();
    }
}
