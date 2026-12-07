using System.Text.Json;

namespace Sunder.Package.Agent.Tools.Web.Backends;

public sealed class FirecrawlWebSearchBackend(HttpClient http) : IWebSearchBackend
{
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public FirecrawlWebSearchBackend(WebSearchHttpClient transport) : this(transport.Client) { }

    private static readonly Uri Endpoint = new("https://mcp.firecrawl.dev/v2/mcp");
    private readonly WebSearchMcpSessions _sessions = new();
    public string BackendId => "firecrawl";

    public async Task<WebSearchBackendResult> SearchAsync(string query, int maxResults, Guid? sessionId,
        string? apiKey, CancellationToken cancellationToken)
    {
        var client = new WebSearchMcpClient(http, Endpoint, ExaWebSearchBackend.MaximumRawResponseBytes,
            BackendId, "firecrawl_search", _sessions.For(sessionId, apiKey), apiKey);
        var response = await client.CallAsync(new { query, limit = Math.Clamp(maxResults, 1, ExaWebSearchBackend.MaximumResultCount) }, cancellationToken);
        using var document = JsonDocument.Parse(response.Text.FirstOrDefault() ?? "");
        if (StructuredWebSearchResults.Property(document.RootElement, "success") is not { ValueKind: JsonValueKind.True })
            throw WebSearchFailure.FromProvider(BackendId, "tools/call", null, null, response.Status, document.RootElement);
        var data = StructuredWebSearchResults.Property(document.RootElement, "data");
        return StructuredWebSearchResults.Normalize(BackendId, query, maxResults,
            StructuredWebSearchResults.Property(data, "web"), "description");
    }
}
