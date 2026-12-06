using Microsoft.Extensions.Logging;
using Sunder.Package.Agent.Mcp.Runtime;

namespace Sunder.Package.Agent.Mcp.Services;

public sealed partial class McpClientConnectionManager
{
    public McpConnectionStatus GetStatus(ConfiguredMcpServerRecord server)
    {
        var live = _connections.Values.Where(connection => string.Equals(connection.ServerId, server.ServerId, StringComparison.OrdinalIgnoreCase)
            && IsReusable(connection, server)).ToArray();
        var previous = LastStatus(server);
        var kind = CurrentKind(server, live.Length != 0, previous);
        var stderr = GetStandardErrorTail(server.ServerId);
        if (kind == McpConnectionStatusKind.Connected)
        {
            var tools = live[0].Tools;
            return new(server.ServerId, kind, "Connected to MCP server.", live.Length,
                tools.Count, tools.Select(tool => tool.Name).ToArray(), previous?.LastChangedAtUtc, StandardErrorTail: stderr);
        }
        if (previous?.Kind == kind)
            return previous with { ActiveConnectionCount = 0, StandardErrorTail = stderr };

        var message = kind switch
        {
            McpConnectionStatusKind.Disabled => "Disabled in MCP settings.",
            McpConnectionStatusKind.Disconnected => "Disconnected from MCP server.",
            _ => "Configured but not connected yet.",
        };
        return new(server.ServerId, kind, message, 0, LastChangedAtUtc: previous?.LastChangedAtUtc, StandardErrorTail: stderr);
    }

    internal IReadOnlyList<McpServerSummary> Summarize(IReadOnlyList<ConfiguredMcpServerRecord> servers)
    {
        var byServer = _connections.Values.ToLookup(connection => connection.ServerId, StringComparer.OrdinalIgnoreCase);
        return servers.Select(server => new McpServerSummary(server,
            CurrentKind(server, byServer[server.ServerId].Any(connection => IsReusable(connection, server)), LastStatus(server)))).ToArray();
    }

    private static McpConnectionStatusKind CurrentKind(ConfiguredMcpServerRecord server, bool live, McpConnectionStatus? previous)
    {
        if (!server.IsEnabled) return McpConnectionStatusKind.Disabled;
        if (live) return McpConnectionStatusKind.Connected;
        return previous?.Kind == McpConnectionStatusKind.Connected ? McpConnectionStatusKind.Disconnected
            : previous?.Kind ?? McpConnectionStatusKind.Idle;
    }

    private McpConnectionStatus? LastStatus(ConfiguredMcpServerRecord server)
        => _statuses.TryGetValue(server.ServerId, out var entry)
            && (entry.Revision == null || entry.Revision == McpServerRevision.Of(server)) ? entry.Status : null;

    private async Task ObserveExitAsync(string key, CachedMcpConnection connection)
    {
        try { await connection.Connection.Completion.WaitAsync(_disposeCancellation.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_disposed) { return; }
        catch (Exception ex) { _logger.LogDebug("MCP transport completed with {ErrorType}.", ex.GetType().Name); }

        // Readers derive liveness from the current connection, even if another one exits late.
        if (!_disposed && _connections.TryGetValue(key, out var current) && ReferenceEquals(current, connection))
            StatusChanged?.Invoke();
    }

    private void SetStatus(ConfiguredMcpServerRecord server, McpConnectionStatusKind kind, string message, string? error = null,
        int? toolCount = null, IReadOnlyList<string>? toolNames = null)
        => SetStatus(server.ServerId, kind, message, error, toolCount, toolNames, McpServerRevision.Of(server));

    private void SetStatus(string serverId, McpConnectionStatusKind kind, string message, string? error = null,
        int? toolCount = null, IReadOnlyList<string>? toolNames = null, McpServerRevision? revision = null)
    {
        _statuses[serverId] = (revision, new McpConnectionStatus(serverId, kind, message, CountActiveConnections(serverId),
            toolCount, toolNames, DateTimeOffset.UtcNow, error, GetStandardErrorTail(serverId)));
        TrimStatusCaches();
        StatusChanged?.Invoke();
    }

    private void TrimStatusCaches()
    {
        if (_statuses.Count <= MaxStatusCacheEntries) return;
        foreach (var candidate in _statuses.Values.Select(entry => entry.Status)
                     .Where(status => CountActiveConnections(status.ServerId) == 0)
                     .OrderBy(status => status.LastChangedAtUtc ?? DateTimeOffset.MinValue)
                     .Take(_statuses.Count - MaxStatusCacheEntries))
        {
            _statuses.TryRemove(candidate.ServerId, out _);
            _standardErrorLines.TryRemove(candidate.ServerId, out _);
        }
    }
}
