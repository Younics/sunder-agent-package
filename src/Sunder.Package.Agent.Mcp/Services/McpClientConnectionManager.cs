using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using Sunder.Package.Agent.Shared.Threading;

namespace Sunder.Package.Agent.Mcp.Services;

public sealed partial class McpClientConnectionManager : IAsyncDisposable
{
    private const int MaxStandardErrorLines = 10;
    private const int MaxStatusCacheEntries = 256;
    private const int DefaultMaxSessionScopedConnections = 64;
    internal const int MaxDiscoveredToolsPerServer = 256;
    internal const int MaxDiscoveryMetadataBytes = 1024 * 1024;
    private static readonly TimeSpan ShutdownWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LeaseDrainTimeout = TimeSpan.FromSeconds(2);
    private readonly ILogger<McpClientConnectionManager> _logger;
    private readonly IMcpClientConnectionFactory _connectionFactory;
    private readonly ConcurrentDictionary<string, CachedMcpConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedMcpToolMetadata> _toolMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly ReferenceCountedKeyedLock<string> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _backgroundRefreshes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeConnectionCancellations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (McpServerRevision? Revision, McpConnectionStatus Status)> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _standardErrorLines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, byte> _cleanedSessionScopes = new();
    private readonly CancellationTokenSource _disposeCancellation = new();
    private readonly SemaphoreSlim _sessionConnectionCapacityGate = new(1, 1);
    private readonly int _maxSessionScopedConnections;
    private volatile bool _disposed;

    internal int KeyedLockCount => _locks.Count;
    internal int CachedStatusCount => _statuses.Count;
    internal int CachedConnectionCount => _connections.Count;

    public McpClientConnectionManager(ILoggerFactory loggerFactory, McpOAuthService? oauthService = null)
        : this(
            loggerFactory,
            new McpClientConnectionFactory(loggerFactory, oauthService),
            DefaultMaxSessionScopedConnections)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal McpClientConnectionManager(Sunder.Sdk.Abstractions.IPackageContext context, McpOAuthService oauth)
        : this(context.Logging.LoggerFactory, oauth) { }

    internal McpClientConnectionManager(
        ILoggerFactory loggerFactory,
        IMcpClientConnectionFactory connectionFactory,
        int maxSessionScopedConnections = DefaultMaxSessionScopedConnections)
    {
        if (maxSessionScopedConnections <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSessionScopedConnections));
        }
        _logger = loggerFactory.CreateLogger<McpClientConnectionManager>();
        _connectionFactory = connectionFactory;
        _maxSessionScopedConnections = maxSessionScopedConnections;
    }

    public event Action? StatusChanged;

    public IReadOnlyList<McpClientTool>? GetCachedTools(ConfiguredMcpServerRecord server)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _toolMetadata.TryGetValue(server.ServerId, out var existing) && IsReusable(existing, server)
            ? existing.Tools
            : null;
    }

    internal async Task<IReadOnlyList<McpClientTool>> ConnectForSettingsAsync(ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers, IReadOnlyDictionary<string, string> environment, CancellationToken token)
        => (await GetConnectionAccessAsync(server, headers, environment, McpTimeoutResolver.ResolveDiscoveryTimeoutMilliseconds(server),
            McpConnectionScope.Shared, acquireInvocationLease: false, token, allowMetadataOnly: false).ConfigureAwait(false)).Tools;

    public void RefreshToolsInBackground(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds)
        => RefreshToolsInBackground(server, headers, environmentVariables, discoveryTimeoutMilliseconds, McpConnectionScope.Shared);

    internal void RefreshToolsInBackground(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        McpConnectionScope scope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = server.ServerId;
        if (_backgroundRefreshes.TryGetValue(key, out var existing) && !existing.IsCompleted)
        {
            return;
        }

        _backgroundRefreshes[key] = Task.Run(async () =>
        {
            try
            {
                await GetToolsCoreAsync(
                    server,
                    headers,
                    environmentVariables,
                    discoveryTimeoutMilliseconds,
                    scope,
                    acquireInvocationLease: false,
                    _disposeCancellation.Token);
            }
            catch (OperationCanceledException) when (_disposeCancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background MCP tool refresh failed for server '{ServerId}'.", server.ServerId);
            }
            finally
            {
                _backgroundRefreshes.TryRemove(key, out _);
            }
        });
    }

    public Task<IReadOnlyList<McpClientTool>> GetToolsAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        CancellationToken cancellationToken = default)
        => GetToolsCoreAsync(
            server,
            headers,
            environmentVariables,
            discoveryTimeoutMilliseconds,
            McpConnectionScope.Shared,
            acquireInvocationLease: false,
            cancellationToken);

    internal Task<IReadOnlyList<McpClientTool>> GetToolsAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        McpConnectionScope scope,
        CancellationToken cancellationToken = default)
        => GetToolsCoreAsync(
            server,
            headers,
            environmentVariables,
            discoveryTimeoutMilliseconds,
            scope,
            acquireInvocationLease: false,
            cancellationToken);

    private async Task<IReadOnlyList<McpClientTool>> GetToolsCoreAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        McpConnectionScope scope,
        bool acquireInvocationLease,
        CancellationToken cancellationToken)
        => (await GetConnectionAccessAsync(
            server,
            headers,
            environmentVariables,
            discoveryTimeoutMilliseconds,
            scope,
            acquireInvocationLease,
            cancellationToken)).Tools;

    private async Task<McpConnectionAccess> GetConnectionAccessAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        McpConnectionScope scope,
        bool acquireInvocationLease,
        CancellationToken cancellationToken,
        bool allowMetadataOnly = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfScopeWasCleaned(scope);
        if (allowMetadataOnly && !acquireInvocationLease
            && _toolMetadata.TryGetValue(server.ServerId, out var metadata)
            && IsReusable(metadata, server))
        {
            return new McpConnectionAccess(metadata.Tools, null);
        }

        var key = BuildConnectionKey(server.ServerId, scope);
        var capacityLease = false;
        if (scope != McpConnectionScope.Shared)
        {
            using var capacityCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _disposeCancellation.Token);
            await _sessionConnectionCapacityGate
                .WaitAsync(capacityCancellation.Token)
                .ConfigureAwait(false);
            capacityLease = true;
            try
            {
                if (!_connections.ContainsKey(key))
                {
                    await EnsureSessionConnectionCapacityAsync(key, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                _sessionConnectionCapacityGate.Release();
                throw;
            }
        }

        try
        {
            using (await _locks.EnterAsync(key, cancellationToken).ConfigureAwait(false))
            {
                if (_connections.TryGetValue(key, out var existing) && IsReusable(existing, server))
                {
                    existing.Touch();
                    if (!acquireInvocationLease)
                    {
                        return new McpConnectionAccess(existing.Tools, null);
                    }

                    if (existing.TryAcquireLease(out var existingLease))
                    {
                        return new McpConnectionAccess(existing.Tools, existingLease);
                    }
                }

                if (allowMetadataOnly && !acquireInvocationLease
                    && _toolMetadata.TryGetValue(server.ServerId, out metadata)
                    && IsReusable(metadata, server))
                {
                    return new McpConnectionAccess(metadata.Tools, null);
                }

                await DisconnectCoreAsync(key);
                IMcpClientConnection? connection = null;
                using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCancellation.Token);
                _activeConnectionCancellations[key] = operationCancellation;
                using var timeout = CreateTimeoutScope(discoveryTimeoutMilliseconds, operationCancellation.Token);
                var phase = "MCP handshake";
                var redactions = headers.Values.Concat(environmentVariables.Values).Where(value => value.Length > 0)
                    .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
                try
                {
                    SetStatus(server, McpConnectionStatusKind.Connecting, $"Connecting to MCP server '{server.DisplayName}'.");
                    connection = await _connectionFactory.ConnectAsync(
                        server,
                        headers,
                        environmentVariables,
                        discoveryTimeoutMilliseconds,
                        line => RecordStandardErrorLine(server.ServerId, Redact(line, redactions)),
                        timeout.Token);
                    phase = "tool listing";
                    SetStatus(server, McpConnectionStatusKind.DiscoveringTools, $"Discovering tools from MCP server '{server.DisplayName}'.");
                    var tools = (await connection.ListToolsAsync(timeout.Token)).ToArray();
                    ValidateDiscoveredTools(server, tools);
                    ThrowIfScopeWasCleaned(scope);
                    timeout.Token.ThrowIfCancellationRequested();
                    var cached = new CachedMcpConnection(server.ServerId, scope, connection, tools, server.PersistenceVersion, server.UpdatedAtUtc);
                    McpClientInvocationLease? lease = null;
                    if (acquireInvocationLease && !cached.TryAcquireLease(out lease))
                    {
                        throw new InvalidOperationException($"MCP connection for server '{server.DisplayName}' completed before it could be leased.");
                    }

                    _connections[key] = cached;
                    _toolMetadata[server.ServerId] = new CachedMcpToolMetadata(tools, server.PersistenceVersion, server.UpdatedAtUtc);
                    connection = null;
                    SetStatus(server, McpConnectionStatusKind.Connected, $"Connected to MCP server '{server.DisplayName}'.", toolCount: tools.Length, toolNames: tools.Select(tool => tool.Name).ToArray());
                    _ = ObserveExitAsync(key, cached);
                    return new McpConnectionAccess(tools, lease);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposeCancellation.IsCancellationRequested || operationCancellation.IsCancellationRequested)
                {
                    await DisposeFailedConnectionAsync(connection);
                    SetStatus(server, McpConnectionStatusKind.Disconnected, $"Connection to MCP server '{server.DisplayName}' was canceled.");
                    throw;
                }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    await DisposeFailedConnectionAsync(connection);
                    operationCancellation.Token.ThrowIfCancellationRequested();
                    if (ex is McpPhaseCanceledException) phase = ex.Message;
                    var limit = McpTimeoutResolver.ResolveEffectiveTimeoutMilliseconds(discoveryTimeoutMilliseconds);
                    var message = $"{phase} timed out after a discovery budget of {limit} ms.";
                    if (limit < McpTimeoutResolver.DefaultDiscoveryTimeoutMilliseconds && server.TimeoutMilliseconds is not > 0)
                        message += " Remove discoveryTimeout to use the 15-second default.";
                    SetStatus(server, McpConnectionStatusKind.Error, message, message);
                    return new McpConnectionAccess([], null);
                }
                catch (InvalidOperationException) when (IsScopeCleaned(scope))
                {
                    await DisposeFailedConnectionAsync(connection);
                    throw;
                }
                catch (Exception ex)
                {
                    await DisposeFailedConnectionAsync(connection);
                    var detail = Redact(ex.Message, redactions);
                    SetStatus(server, McpConnectionStatusKind.Error, $"MCP server '{server.DisplayName}' is unavailable: {detail}", detail);
                    _logger.LogWarning("Failed to connect to MCP server '{ServerId}' ({ErrorType}).", server.ServerId, ex.GetType().Name);
                    return new McpConnectionAccess([], null);
                }
                finally
                {
                    _activeConnectionCancellations.TryRemove(key, out _);
                }
            }
        }
        finally
        {
            if (capacityLease)
            {
                _sessionConnectionCapacityGate.Release();
            }
        }
    }

    internal Task<McpClientInvocationLease?> AcquireClientLeaseAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        CancellationToken cancellationToken = default)
        => AcquireClientLeaseCoreAsync(
            server,
            headers,
            environmentVariables,
            discoveryTimeoutMilliseconds,
            McpConnectionScope.Shared,
            cancellationToken);

    internal Task<McpClientInvocationLease?> AcquireClientLeaseAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        McpConnectionScope scope,
        CancellationToken cancellationToken = default)
        => AcquireClientLeaseCoreAsync(server, headers, environmentVariables, discoveryTimeoutMilliseconds, scope, cancellationToken);

    private async Task<McpClientInvocationLease?> AcquireClientLeaseCoreAsync(
        ConfiguredMcpServerRecord server,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> environmentVariables,
        int? discoveryTimeoutMilliseconds,
        McpConnectionScope scope,
        CancellationToken cancellationToken)
    {
        var access = await GetConnectionAccessAsync(
            server,
            headers,
            environmentVariables,
            discoveryTimeoutMilliseconds,
            scope,
            acquireInvocationLease: true,
            cancellationToken);
        return access.Lease;
    }

    public async Task DisconnectServerAsync(string serverId)
    {
        var connectionKeys = _connections
            .Where(entry => string.Equals(entry.Value.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Key)
            .Concat(_activeConnectionCancellations.Keys.Where(key => IsConnectionKeyForServer(key, serverId)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var key in connectionKeys)
        {
            await DisconnectWithGateAsync(key).ConfigureAwait(false);
        }

        if (connectionKeys.Length == 0)
        {
            SetStatus(serverId, McpConnectionStatusKind.Disconnected, "Disconnected from MCP server.");
        }
    }

    public async Task ReconnectServerAsync(string serverId)
    {
        _toolMetadata.TryRemove(serverId, out _);
        await DisconnectServerAsync(serverId).ConfigureAwait(false);
        _toolMetadata.TryRemove(serverId, out _);
        _statuses.TryRemove(serverId, out _);
        _standardErrorLines.TryRemove(serverId, out _);
        StatusChanged?.Invoke();
    }

    internal async Task DisconnectSessionAsync(Guid sessionId)
    {
        _cleanedSessionScopes.TryAdd(sessionId, 0);
        var keys = _connections
            .Where(entry => entry.Value.Scope.IsForSession(sessionId))
            .Select(entry => entry.Key)
            .Concat(_activeConnectionCancellations.Keys.Where(key =>
                IsConnectionKeyForSession(key, sessionId)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var key in keys)
        {
            await DisconnectWithGateAsync(key).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _disposeCancellation.CancelAsync();
        foreach (var cancellation in _activeConnectionCancellations.Values)
        {
            await TryCancelAsync(cancellation);
        }

        try
        {
            await Task.WhenAll(_backgroundRefreshes.Values.ToArray()).WaitAsync(ShutdownWaitTimeout);
        }
        catch (Exception ex) when (ex is OperationCanceledException or AggregateException or TimeoutException)
        {
            _logger.LogDebug(ex, "MCP background refreshes stopped during disposal.");
        }

        var keys = _connections.Keys
            .Concat(_activeConnectionCancellations.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var key in keys)
        {
            try
            {
                using var timeout = new CancellationTokenSource(ShutdownWaitTimeout);
                using (await _locks.EnterAsync(key, timeout.Token).ConfigureAwait(false))
                {
                    await DisconnectCoreAsync(key).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Timed out waiting to shut down MCP connection '{ConnectionKey}'.", key);
            }
        }

        _toolMetadata.Clear();
        _statuses.Clear();
        _standardErrorLines.Clear();
        _cleanedSessionScopes.Clear();

        _disposeCancellation.Dispose();
    }

    private async Task DisconnectWithGateAsync(string connectionKey)
    {
        if (_activeConnectionCancellations.TryGetValue(connectionKey, out var cancellation))
        {
            await TryCancelAsync(cancellation);
        }

        using var timeout = new CancellationTokenSource(ShutdownWaitTimeout);
        try
        {
            using (await _locks.EnterAsync(connectionKey, timeout.Token).ConfigureAwait(false))
            {
                await DisconnectCoreAsync(connectionKey).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var separator = connectionKey.IndexOf('\0');
            var serverId = separator < 0 ? connectionKey : connectionKey[..separator];
            SetStatus(serverId, McpConnectionStatusKind.Error, "Timed out while disconnecting from MCP server.");
            _logger.LogWarning("Timed out waiting for MCP connection gate '{ConnectionKey}' during disconnect.", connectionKey);
        }
    }

    private async Task DisconnectCoreAsync(string connectionKey)
    {
        if (_connections.TryRemove(connectionKey, out var connection))
        {
            connection.Retire();
            try
            {
                await connection.WaitForLeasesAsync().WaitAsync(LeaseDrainTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning(
                    "Timed out waiting for invocation leases before disconnecting MCP server '{ServerId}'.",
                    connection.ServerId);
            }

            try
            {
                await connection.Connection.DisposeAsync().AsTask().WaitAsync(ShutdownWaitTimeout).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to dispose MCP client for server '{ServerId}'.", connection.ServerId);
            }

            if (CountActiveConnections(connection.ServerId) == 0)
            {
                SetStatus(connection.ServerId, McpConnectionStatusKind.Disconnected, "Disconnected from MCP server.");
            }
            else
            {
                StatusChanged?.Invoke();
            }
        }
    }

    private async ValueTask DisposeFailedConnectionAsync(IMcpClientConnection? connection)
    {
        if (connection is null)
        {
            return;
        }

        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose failed MCP client connection.");
        }
    }

    private static string Redact(string text, string[] values)
    {
        foreach (var value in values) text = text.Replace(value, "***", StringComparison.Ordinal);
        return text;
    }

    private void RecordStandardErrorLine(string serverId, string line)
    {
        var queue = _standardErrorLines.GetOrAdd(serverId, _ => new ConcurrentQueue<string>());
        queue.Enqueue(line);
        while (queue.Count > MaxStandardErrorLines && queue.TryDequeue(out _))
        {
        }

        StatusChanged?.Invoke();
    }

    private int CountActiveConnections(string serverId)
        => _connections.Values.Count(connection => string.Equals(connection.ServerId, serverId, StringComparison.OrdinalIgnoreCase) && IsAlive(connection));

    private IReadOnlyList<string> GetStandardErrorTail(string serverId)
        => _standardErrorLines.TryGetValue(serverId, out var queue) ? queue.ToArray() : [];

    private TimeoutScope CreateTimeoutScope(int? milliseconds, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCancellation.Token);
        source.CancelAfter(McpTimeoutResolver.ResolveEffectiveTimeoutMilliseconds(milliseconds)!.Value);

        return new TimeoutScope(source.Token, source);
    }

    private static bool IsReusable(CachedMcpConnection existing, ConfiguredMcpServerRecord server)
        => existing.PersistenceVersion == server.PersistenceVersion && existing.ServerUpdatedAtUtc == server.UpdatedAtUtc && IsAlive(existing);

    private static bool IsReusable(CachedMcpToolMetadata existing, ConfiguredMcpServerRecord server)
        => existing.PersistenceVersion == server.PersistenceVersion && existing.ServerUpdatedAtUtc == server.UpdatedAtUtc;

    private static bool IsAlive(CachedMcpConnection existing) => !existing.Connection.Completion.IsCompleted;

    private static async Task TryCancelAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await cancellation.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string BuildConnectionKey(string serverId, McpConnectionScope scope)
        => $"{serverId}\0{scope.ScopeId}";

    private static bool IsConnectionKeyForServer(string connectionKey, string serverId)
        => connectionKey.StartsWith(serverId + "\0", StringComparison.OrdinalIgnoreCase);

    private static bool IsConnectionKeyForSession(string connectionKey, Guid sessionId)
    {
        var separator = connectionKey.IndexOf('\0');
        return separator >= 0
               && connectionKey.AsSpan(separator + 1).StartsWith(
                   $"session:{sessionId:N}:",
                   StringComparison.OrdinalIgnoreCase);
    }

    private bool IsScopeCleaned(McpConnectionScope scope)
        => scope.TryGetSessionId(out var sessionId)
           && _cleanedSessionScopes.ContainsKey(sessionId);

    private void ThrowIfScopeWasCleaned(McpConnectionScope scope)
    {
        if (IsScopeCleaned(scope))
        {
            throw new InvalidOperationException(
                "The MCP session scope was cleaned and cannot create new connections.");
        }
    }

    private async Task EnsureSessionConnectionCapacityAsync(
        string requestedKey,
        CancellationToken cancellationToken)
    {
        while (_connections.Values.Count(connection =>
                   connection.Scope != McpConnectionScope.Shared) >= _maxSessionScopedConnections)
        {
            var candidate = _connections
                .Where(entry => entry.Key != requestedKey
                                && entry.Value.Scope != McpConnectionScope.Shared
                                && entry.Value.CanEvict)
                .OrderBy(entry => entry.Value.LastUsedAtUtc)
                .FirstOrDefault();
            if (candidate.Key is null)
            {
                throw new InvalidOperationException(
                    "The MCP session connection limit is reached and every connection is in use.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await TryEvictIdleConnectionAsync(candidate.Key, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryEvictIdleConnectionAsync(
        string connectionKey,
        CancellationToken cancellationToken)
    {
        using (await _locks.EnterAsync(connectionKey, cancellationToken).ConfigureAwait(false))
        {
            if (!_connections.TryGetValue(connectionKey, out var connection)
                || !connection.CanEvict)
            {
                return false;
            }

            await DisconnectCoreAsync(connectionKey).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class CachedMcpConnection(
        string serverId,
        McpConnectionScope scope,
        IMcpClientConnection connection,
        IReadOnlyList<McpClientTool> tools,
        int persistenceVersion,
        DateTimeOffset serverUpdatedAtUtc)
    {
        private readonly object _sync = new();
        private TaskCompletionSource? _leasesDrained;
        private int _activeLeaseCount;
        private bool _retired;
        private long _lastUsedUtcTicks = DateTimeOffset.UtcNow.UtcTicks;

        public string ServerId { get; } = serverId;
        public McpConnectionScope Scope { get; } = scope;
        public IMcpClientConnection Connection { get; } = connection;
        public IReadOnlyList<McpClientTool> Tools { get; } = tools;
        public int PersistenceVersion { get; } = persistenceVersion;
        public DateTimeOffset ServerUpdatedAtUtc { get; } = serverUpdatedAtUtc;
        public DateTimeOffset LastUsedAtUtc => new(Interlocked.Read(ref _lastUsedUtcTicks), TimeSpan.Zero);
        public bool CanEvict
        {
            get
            {
                lock (_sync)
                {
                    return !_retired && _activeLeaseCount == 0;
                }
            }
        }

        public void Touch() => Interlocked.Exchange(ref _lastUsedUtcTicks, DateTimeOffset.UtcNow.UtcTicks);

        public bool TryAcquireLease(out McpClientInvocationLease? lease)
        {
            lock (_sync)
            {
                if (_retired || Connection.Completion.IsCompleted)
                {
                    lease = null;
                    return false;
                }

                _activeLeaseCount++;
                Touch();
                lease = new McpClientInvocationLease(Connection, ReleaseLease);
                return true;
            }
        }

        public void Retire()
        {
            lock (_sync)
            {
                _retired = true;
                if (_activeLeaseCount > 0)
                {
                    _leasesDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }

        public Task WaitForLeasesAsync()
        {
            lock (_sync)
            {
                return _leasesDrained?.Task ?? Task.CompletedTask;
            }
        }

        private void ReleaseLease()
        {
            TaskCompletionSource? drained = null;
            lock (_sync)
            {
                Touch();
                if (--_activeLeaseCount == 0 && _retired)
                {
                    drained = _leasesDrained;
                    _leasesDrained = null;
                }
            }

            drained?.TrySetResult();
        }
    }

    private sealed record CachedMcpToolMetadata(
        IReadOnlyList<McpClientTool> Tools,
        int PersistenceVersion,
        DateTimeOffset ServerUpdatedAtUtc);

    private sealed record McpConnectionAccess(
        IReadOnlyList<McpClientTool> Tools,
        McpClientInvocationLease? Lease);

    private sealed class TimeoutScope(CancellationToken token, CancellationTokenSource source) : IDisposable
    {
        public CancellationToken Token { get; } = token;

        public void Dispose() => source.Dispose();
    }
}
