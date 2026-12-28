using Sunder.Package.Agent.Mcp.Runtime;

namespace Sunder.Package.Agent.Mcp.Services;

// Only these messages can cross the paired boundary. Parser, vault and transport
// exceptions can contain values from the configuration or the Host filesystem.
internal sealed class McpDraftException(string message) : Exception(message);

public sealed partial class McpServerCatalogService
{
    internal const int MaxDrafts = 128;

    internal static ConfiguredMcpServerRecord PairedSummary(ConfiguredMcpServerRecord server)
    {
        // Construct an allowlist. In particular, a native server's URL, arguments,
        // working directory, source, OAuth and credential names are private.
        var summary = new ConfiguredMcpServerRecord
        {
            ServerId = server.ServerId,
            Name = server.Name,
            DisplayName = server.DisplayName,
            IsEnabled = server.IsEnabled,
            TransportType = server.TransportType,
            PersistenceVersion = server.PersistenceVersion,
            UpdatedAtUtc = server.UpdatedAtUtc,
        };
        if (!IsDraft(server)) return summary;
        return summary with
        {
            SourceKind = McpDraftKey.Source,
            EndpointUrl = server.EndpointUrl,
            HeaderNames = server.HeaderNames,
            TimeoutMilliseconds = server.TimeoutMilliseconds,
            DiscoveryTimeoutMilliseconds = server.DiscoveryTimeoutMilliseconds,
            ToolTimeoutMilliseconds = server.ToolTimeoutMilliseconds,
        };
    }

    private static bool IsDraft(ConfiguredMcpServerRecord server)
        => server is { SourceKind: McpDraftKey.Source, IsEnabled: false, IsExternallyManaged: false }
            && Guid.TryParseExact(server.ServerId, "N", out _) && SupportsDraft(server);

    private static bool SupportsDraft(ConfiguredMcpServerRecord server)
        => server is
        {
            TransportType: ConfiguredMcpTransportType.HttpSse, CommandParts.Length: 0, WorkingDirectory: null,
            OAuthEnabled: false, OAuthClientId: null, OAuthScopes.Length: 0, EnvironmentVariableNames.Length: 0,
            EndpointUrl.Length: <= 2048, Name.Length: <= 128, HeaderNames.Length: <= 32,
        }
        && server.HeaderNames.All(name => name.Length is > 0 and <= 128
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && !string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase))
        && Uri.TryCreate(server.EndpointUrl, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0
        && url.Query.Length == 0 && url.Fragment.Length == 0
        && !server.EndpointUrl.Any(char.IsControl);

    // Derive the persisted record exclusively from Worker-parsed settings.
    // Creating a server never accepts a client-selected identity or revision.
    internal static McpServerCatalogWrite? AsDraft(McpServerCatalogWrite write)
    {
        var server = write.Server;
        if (!SupportsDraft(server) || write.Headers.Values.Any(value =>
            value.Length > 16 * 1024 || value.Any(char.IsControl))) return null;
        return write with
        {
            Server = server with
            {
                SourceKind = McpDraftKey.Source, IsEnabled = false, DisplayName = server.Name, Description = null,
            },
        };
    }

    internal async Task<McpEditorDocument> SaveDraftAsync(McpDraftEdit edit, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(edit.Name) || string.IsNullOrWhiteSpace(edit.Text))
            throw new McpDraftException("Enter a server name and a remote configuration.");
        await _mutationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = edit.Existing is null ? null : await RequireDraftAsync(edit.Existing, token).ConfigureAwait(false);
            var parsed = McpConfigurationDocument.Parse(current?.ServerId ?? Guid.NewGuid().ToString("N"),
                NormalizeServerName(edit.Name), edit.Text, current);
            var draft = AsDraft(new(parsed.Server, parsed.Headers, parsed.EnvironmentVariables,
                RetainMissingSecretValues: true, ExpectedRevision: parsed.ExpectedRevision))
                ?? throw new McpDraftException("Use an HTTPS URL without credentials, a query or a fragment. Configure local commands and OAuth on the Host.");
            if (current is { HeaderNames.Length: > 0 } && current.EndpointUrl != draft.Server.EndpointUrl)
                throw new McpDraftException("Remove the saved headers and save before changing the URL.");
            var writes = await ApplyBatchCoreAsync([draft], [], token, reviewed: true, paired: true).ConfigureAwait(false);
            var saved = PairedSummary(writes[0].Persisted);
            return new(McpConfigurationDocument.BuildRedactedEditorText(saved), saved, saved.HeaderNames, []);
        }
        finally { _mutationGate.Release(); }
    }

    internal async Task DeleteDraftAsync(McpDraftKey key, CancellationToken token)
    {
        await _mutationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = await RequireDraftAsync(key, token).ConfigureAwait(false);
            await ApplyBatchCoreAsync([], [current.ServerId], token).ConfigureAwait(false);
        }
        finally { _mutationGate.Release(); }
    }

    private async Task<ConfiguredMcpServerRecord> RequireDraftAsync(McpDraftKey key, CancellationToken token)
    {
        if (Guid.TryParseExact(key.ServerId, "N", out _)
            && await GetServerAsync(key.ServerId, token).ConfigureAwait(false) is { } current
            && IsDraft(current) && McpDraftKey.Of(current) == key) return current;
        throw new McpDraftException("This draft changed or is now managed on the Host. Reopen the server.");
    }

    internal async Task AddDraftsAsync(IReadOnlyList<McpServerCatalogWrite> drafts, CancellationToken token)
    {
        await _mutationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await ApplyBatchCoreAsync(drafts, [], token, reviewed: true, paired: true).ConfigureAwait(false);
        }
        finally { _mutationGate.Release(); }
    }
}
