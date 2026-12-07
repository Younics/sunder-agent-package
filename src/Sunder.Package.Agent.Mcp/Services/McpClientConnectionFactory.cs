using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Sunder.Package.Agent.Mcp.Services;

internal interface IMcpClientConnectionFactory
{
    Task<IMcpClientConnection> ConnectAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        Action<string> standardError,
        CancellationToken cancellationToken);
}

internal interface IMcpClientConnection : IAsyncDisposable
{
    McpClient? Client { get; }

    bool CanInvokeTools => Client is not null;

    Task Completion { get; }

    Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken);

    ValueTask<CallToolResult> CallToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
        => ValueTask.FromException<CallToolResult>(new NotSupportedException("This MCP connection cannot invoke tools."));
}

internal sealed class McpClientConnectionFactory(
    ILoggerFactory loggerFactory,
    McpOAuthService? oauthService) : IMcpClientConnectionFactory
{
    private readonly ILogger<McpClientConnectionManager> _logger = loggerFactory.CreateLogger<McpClientConnectionManager>();

    public async Task<IMcpClientConnection> ConnectAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        Action<string> standardError,
        CancellationToken cancellationToken)
    {
        return server.TransportType switch
        {
            ConfiguredMcpTransportType.Stdio => await ConnectStdioAsync(server, environmentVariables, discoveryTimeoutMilliseconds, standardError, cancellationToken),
            ConfiguredMcpTransportType.HttpSse => await ConnectHttpAsync(server, headers, discoveryTimeoutMilliseconds, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported MCP transport '{server.TransportType}'."),
        };
    }

    private async Task<IMcpClientConnection> ConnectStdioAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? timeoutMilliseconds,
        Action<string> standardError,
        CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        var options = CreateClientOptions(timeoutMilliseconds);
        var phase = "command lookup";
        try
        {
            var launch = await McpCommandResolver.ResolveAsync(server, environmentVariables, standardError, _logger, cancellationToken);
            phase = "process startup";
            var transport = new StdioStartup(new StdioClientTransport(launch, loggerFactory), () =>
            {
                phase = "MCP handshake";
                var remaining = options.InitializationTimeout - Stopwatch.GetElapsedTime(start);
                // The outer deadline still covers lookup, process creation, negotiation and tools/list.
                // Reserve at least half the remaining budget for a peer that ignores server/discover.
                options.DiscoverProbeTimeout = TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds / 2, 1, 5000));
            });
            var client = await McpClient.CreateAsync(transport, options, loggerFactory, cancellationToken);
            return new SdkMcpClientConnection(client, ownedHttpClient: null);
        }
        catch (OperationCanceledException ex)
        {
            throw new McpPhaseCanceledException(phase, ex, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new McpPhaseCanceledException(phase, ex, cancellationToken);
        }
    }

    private async Task<IMcpClientConnection> ConnectHttpAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        int? timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        McpTransportSecurity.ValidateRemoteEndpoint(server, headers);
        if (string.IsNullOrWhiteSpace(server.EndpointUrl))
        {
            throw new InvalidOperationException($"MCP server '{server.DisplayName}' is missing an endpoint URL.");
        }

        var options = new HttpClientTransportOptions
        {
            Name = server.DisplayName,
            Endpoint = new Uri(server.EndpointUrl),
            TransportMode = HttpTransportMode.AutoDetect,
            ConnectionTimeout = ToDiscoveryTimeout(timeoutMilliseconds),
            AdditionalHeaders = headers.Count == 0 ? null : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase),
            OAuth = oauthService is null
                ? null
                : await oauthService.CreateClientOptionsAsync(server, allowInteractive: false, cancellationToken),
        };
        var httpClient = McpJsonRequestHandler.CreateClient();
        try
        {
            var transport = new HttpClientTransport(options, httpClient, loggerFactory);
            var client = await McpClient.CreateAsync(transport, CreateClientOptions(timeoutMilliseconds), loggerFactory, cancellationToken);
            return new SdkMcpClientConnection(client, httpClient);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    private static McpClientOptions CreateClientOptions(int? timeoutMilliseconds)
        => new() { InitializationTimeout = ToDiscoveryTimeout(timeoutMilliseconds) };

    private sealed class StdioStartup(StdioClientTransport transport, Action started) : IClientTransport
    {
        public string Name => transport.Name;

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var session = await transport.ConnectAsync(cancellationToken).ConfigureAwait(false);
            started();
            return session;
        }
    }

    private static TimeSpan ToDiscoveryTimeout(int? timeoutMilliseconds)
        => TimeSpan.FromMilliseconds(timeoutMilliseconds is > 0
            ? Math.Min(timeoutMilliseconds.Value, McpTimeoutResolver.MaximumDiscoveryTimeoutMilliseconds)
            : McpTimeoutResolver.DefaultDiscoveryTimeoutMilliseconds);

    private sealed class SdkMcpClientConnection(McpClient client, HttpClient? ownedHttpClient) : IMcpClientConnection
    {
        public McpClient? Client => client;

        public bool CanInvokeTools => true;

        public Task Completion => client.Completion;

        public async Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken)
            => (await client.ListToolsAsync(cancellationToken: cancellationToken)).ToArray();

        public ValueTask<CallToolResult> CallToolAsync(
            string toolName,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken)
            => client.CallToolAsync(
                toolName,
                arguments,
                progress: null,
                options: null,
                cancellationToken: cancellationToken);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await client.DisposeAsync();
            }
            finally
            {
                ownedHttpClient?.Dispose();
            }
        }
    }
}

internal sealed class McpPhaseCanceledException(string phase, Exception inner, CancellationToken token)
    : OperationCanceledException(phase, inner, token);

internal sealed class McpJsonRequestHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    internal const int MaximumRequestBytes = 8 * 1024 * 1024;

    internal static HttpClient CreateClient(HttpMessageHandler? transport = null)
        => new(new McpJsonRequestHandler(transport ?? new HttpClientHandler())) { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.Content is { } content
            && string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            // HttpContent computes Content-Length from the serialized buffer. Leave the response stream to the SDK.
            await content.LoadIntoBufferAsync(MaximumRequestBytes, cancellationToken).ConfigureAwait(false);
            request.Headers.TransferEncodingChunked = false;
        }
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
