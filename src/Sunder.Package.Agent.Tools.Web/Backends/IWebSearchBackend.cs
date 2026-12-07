namespace Sunder.Package.Agent.Tools.Web.Backends;

internal interface IWebSearchBackend
{
    string BackendId { get; }
    Task<WebSearchBackendResult> SearchAsync(string query, int maxResults, Guid? sessionId,
        string? apiKey, CancellationToken cancellationToken);
}
