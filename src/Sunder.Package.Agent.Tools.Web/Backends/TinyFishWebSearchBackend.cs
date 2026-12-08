using System.Text.Json;

namespace Sunder.Package.Agent.Tools.Web.Backends;

public sealed class TinyFishWebSearchBackend(HttpClient http) : IWebSearchBackend
{
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public TinyFishWebSearchBackend(WebSearchHttpClient transport) : this(transport.Client) { }

    private static readonly Uri Endpoint = new("https://agent.tinyfish.ai/mcp");
    private readonly WebSearchMcpSessions _sessions = new();
    public string BackendId => "tinyfish";

    public async Task<WebSearchBackendResult> SearchAsync(string query, int maxResults, Guid? sessionId,
        string? apiKey, CancellationToken cancellationToken)
    {
        var keyed = !string.IsNullOrWhiteSpace(apiKey);
        var client = new WebSearchMcpClient(http, Endpoint, ExaWebSearchBackend.MaximumRawResponseBytes,
            BackendId, "search", _sessions.For(sessionId, apiKey),
            accessHeader: keyed ? new("X-API-Key", apiKey!) : new("X-TinyFish-Access-Mode", "keyless"),
            requireSessionId: keyed);
        var response = await client.CallAsync(new { query }, cancellationToken);
        using var document = JsonDocument.Parse(response.Text.FirstOrDefault() ?? "");
        return StructuredWebSearchResults.Normalize(BackendId, query, maxResults,
            StructuredWebSearchResults.Property(document.RootElement, "results"), "snippet");
    }
}
