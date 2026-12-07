using System.Net.Http.Json;
using System.Text.Json;

namespace Sunder.Package.Agent.Tools.Web.Backends;

public sealed class TavilyWebSearchBackend(HttpClient http) : IWebSearchBackend
{
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public TavilyWebSearchBackend(WebSearchHttpClient transport) : this(transport.Client) { }

    public string BackendId => "tavily";

    public async Task<WebSearchBackendResult> SearchAsync(string query, int maxResults, Guid? sessionId,
        string? apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("sunder-agent-web/1.0.0");
        if (string.IsNullOrWhiteSpace(apiKey)) request.Headers.Add("X-Tavily-Access-Mode", "keyless");
        else request.Headers.Authorization = new("Bearer", apiKey);
        request.Content = JsonContent.Create(new
        {
            query, search_depth = "basic", max_results = Math.Clamp(maxResults, 1, ExaWebSearchBackend.MaximumResultCount),
        });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        WebSearchFailure.EnsureHttpSuccess(response, BackendId, "search");
        var bytes = await WebSearchMcpClient.ReadBoundedBytesAsync(response.Content, cancellationToken);
        using var document = JsonDocument.Parse(bytes);
        return StructuredWebSearchResults.Normalize(BackendId, query, maxResults,
            StructuredWebSearchResults.Property(document.RootElement, "results"), "content");
    }
}
