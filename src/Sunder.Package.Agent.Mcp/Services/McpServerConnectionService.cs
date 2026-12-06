using ModelContextProtocol.Client;

namespace Sunder.Package.Agent.Mcp.Services;

public sealed class McpServerConnectionService(
    McpServerCatalogService catalog,
    McpClientConnectionManager connections,
    McpOAuthService? oauthService)
{
    internal event Action? StatusChanged
    {
        add => connections.StatusChanged += value;
        remove => connections.StatusChanged -= value;
    }

    internal async Task<IReadOnlyList<McpClientTool>> DiscoverAsync(
        ConfiguredMcpServerRecord server,
        bool reconnect,
        CancellationToken cancellationToken)
    {
        if (reconnect)
        {
            await connections.ReconnectServerAsync(server.ServerId).ConfigureAwait(false);
        }

        return await connections.GetToolsAsync(
            server,
            await catalog.GetHeadersAsync(server, cancellationToken),
            await catalog.GetEnvironmentVariablesAsync(server, cancellationToken),
            McpTimeoutResolver.ResolveDiscoveryTimeoutMilliseconds(server),
            cancellationToken).ConfigureAwait(false);
    }

    internal Task DisconnectAsync(string serverId) => connections.DisconnectServerAsync(serverId);

    internal async Task<McpConnectionPresentation> GetPresentationAsync(
        ConfiguredMcpServerRecord server,
        CancellationToken cancellationToken = default)
    {
        var status = connections.GetStatus(server);
        var authorized = server.OAuthEnabled && oauthService is not null
            && await oauthService.HasCachedAuthorizationAsync(server.ServerId, cancellationToken);
        var detail = status.Kind switch
        {
            McpConnectionStatusKind.Disabled => "Set enabled to true in the configuration to connect.",
            _ when server.OAuthEnabled && !authorized => "Sign in with your browser before connecting.",
            McpConnectionStatusKind.Connected when status.ToolCount == 0 => "Connected, but the server returned no tools.",
            McpConnectionStatusKind.Connected when status.ToolCount == 1 => "1 tool available. Select this server on an agent profile to use it.",
            McpConnectionStatusKind.Connected => $"{status.ToolCount} tools available. Select this server on an agent profile to use them.",
            McpConnectionStatusKind.Idle or McpConnectionStatusKind.Disconnected => "Connect to verify the saved configuration and list its tools.",
            _ => string.Empty,
        };

        List<string> diagnostics =
        [
            $"Status: {status.Kind}",
            $"Message: {status.Message}",
            $"Active connections: {status.ActiveConnectionCount}",
            $"Discovered tools: {status.ToolCount?.ToString() ?? "Not checked"}",
        ];
        if (server.OAuthEnabled)
        {
            diagnostics.Add($"OAuth authorization: {(authorized ? "Cached" : "Required")}");
        }
        if (status.LastChangedAtUtc is not null)
        {
            diagnostics.Add($"Updated: {status.LastChangedAtUtc.Value:yyyy-MM-dd HH:mm:ss} UTC");
        }

        AddSection(diagnostics, "Tools:", status.ToolNames?.Select(name => "- " + name));
        AddSection(diagnostics, "Error:", string.IsNullOrWhiteSpace(status.Error) ? null : [status.Error]);
        AddSection(diagnostics, "stderr:", status.StandardErrorTail);
        return new McpConnectionPresentation(status, detail, string.Join(Environment.NewLine, diagnostics)) { HasAuthorization = authorized };
    }

    private static void AddSection(ICollection<string> lines, string heading, IEnumerable<string>? values)
    {
        var items = values?.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() ?? [];
        if (items.Length == 0)
        {
            return;
        }

        lines.Add(string.Empty);
        lines.Add(heading);
        foreach (var item in items)
        {
            lines.Add(item);
        }
    }
}
