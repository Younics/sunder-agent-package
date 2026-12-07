namespace Sunder.Package.Agent.Tools.Web.Backends;

public sealed class WebSearchHttpClient : IDisposable
{
    internal HttpClient Client { get; } = CreateClient();

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public void Dispose() => Client.Dispose();
}
