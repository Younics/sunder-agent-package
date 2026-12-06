namespace Sunder.Package.Agent.Mcp;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
public sealed record ConfiguredMcpServerRecord
{
    public int PersistenceVersion { get; init; }

    public string ServerId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string? Description { get; init; }

    public bool IsEnabled { get; init; } = true;

    public ConfiguredMcpTransportType TransportType { get; init; }

    public string[] CommandParts { get; init; } = [];

    public string? WorkingDirectory { get; init; }

    public string? EndpointUrl { get; init; }

    public int? TimeoutMilliseconds { get; init; }

    public int? DiscoveryTimeoutMilliseconds { get; init; }

    public int? ToolTimeoutMilliseconds { get; init; }

    public string[] HeaderNames { get; init; } = [];

    public string[] EnvironmentVariableNames { get; init; } = [];

    public bool OAuthEnabled { get; init; }

    public string[] OAuthScopes { get; init; } = [];

    public string? OAuthClientId { get; init; }

    public string? SourceKind { get; init; }

    public string? SourceUri { get; init; }

    public string? SourceName { get; init; }

    public string? LastImportedHash { get; init; }

    public bool IsExternallyManaged { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }

    public DateTimeOffset UpdatedAtUtc { get; init; }
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpServerRevision(int Version, DateTimeOffset UpdatedAtUtc)
{
    internal static McpServerRevision? Of(ConfiguredMcpServerRecord? server)
        => server is null ? null : new(server.PersistenceVersion, server.UpdatedAtUtc);
}
