namespace Sunder.Package.Agent.Mcp.Services;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class McpTransportSecurity
{
    public static void ValidateRemoteEndpoint(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        if (server.TransportType != ConfiguredMcpTransportType.HttpSse)
        {
            return;
        }

        if (!Uri.TryCreate(server.EndpointUrl, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
        {
            throw new McpManagementOperationException(
                "Remote MCP endpoints must use an absolute HTTP or HTTPS URL.");
        }

        if (!string.IsNullOrWhiteSpace(endpoint.UserInfo))
        {
            throw new McpManagementOperationException(
                "Remote MCP endpoint URLs must not contain user-info credentials. Use secret-backed headers or OAuth over HTTPS.");
        }

        if (server.HeaderNames.Concat(headers?.Keys ?? []).Any(name =>
                string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)))
            throw new McpManagementOperationException("Remove Content-Length and Transfer-Encoding from custom headers. The MCP transport sets request framing.");

        var hasCredentials = server.OAuthEnabled
                             || server.HeaderNames.Length > 0
                             || headers is { Count: > 0 }
                             || !string.IsNullOrEmpty(endpoint.Query);
        if (string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !endpoint.IsLoopback
            && hasCredentials)
        {
            throw new McpManagementOperationException(
                "Non-loopback MCP endpoints that use credentials must use HTTPS.");
        }
    }
}
