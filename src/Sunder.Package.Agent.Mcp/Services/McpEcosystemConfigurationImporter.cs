using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sunder.Package.Agent.Shared.Importing;

namespace Sunder.Package.Agent.Mcp.Services;

public sealed class McpEcosystemConfigurationImporter(McpServerCatalogService serverCatalog) : IDisposable
{
    public const string SunderConfigurationSourceKind = "sunder-config";
    private readonly PendingImport<McpServerCatalogWrite> _pending = new(message => new McpManagementOperationException(message));

    internal Task<ImportPreview> PreviewCommonAsync(CancellationToken token)
        => PreviewFilesAsync(EnumerateCommonConfigurationPaths().Where(File.Exists).Distinct(StringComparer.Ordinal), token);

    internal async Task<ImportPreview> PreviewFilesAsync(IEnumerable<string> paths, CancellationToken token)
    {
        var id = _pending.BeginScan(token);
        var servers = await serverCatalog.ListServersAsync(token).ConfigureAwait(false);
        var scan = new Scan();
        foreach (var path in paths)
        {
            using var document = await McpConfigurationSourceReader.ReadAsync(path, token).ConfigureAwait(false);
            var label = $"{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileName(path)}";
            scan.Add(label, Prepare(path, document.RootElement, servers, McpConfigurationImportOptions.Manual, token));
        }
        token.ThrowIfCancellationRequested();
        return scan.Publish(_pending, id);
    }

    internal async Task<ImportPreview> PreviewDocumentAsync(string fileName,
        Func<CancellationToken, ValueTask<string>> readText, CancellationToken token)
    {
        var id = _pending.BeginScan(token);
        var text = await readText(token).ConfigureAwait(false);
        using var document = McpConfigurationSourceReader.Parse(text);
        var servers = await serverCatalog.ListServersAsync(token).ConfigureAwait(false);
        var scan = new Scan();
        scan.Add(fileName, Prepare(fileName, document.RootElement, servers, McpConfigurationImportOptions.Manual, token));
        token.ThrowIfCancellationRequested();
        return scan.Publish(_pending, id);
    }

    internal Task<McpConfigurationImportResult> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken token)
        => _pending.ApplyAsync(id, indexes, async (selected, preview) =>
        {
            await serverCatalog.ApplyBatchAsync(selected, [], token, reviewed: true).ConfigureAwait(false);
            return new McpConfigurationImportResult(selected.Count, preview.Skipped,
                preview.MissingCredentials ? ["Skipped an unresolved credential reference."] : []);
        }, token);

    internal void DiscardImport(Guid id) => _pending.Discard(id);
    public void Dispose() => _pending.Dispose();

    // A Sunder-managed file is authoritative for its own entries. Manual
    // selections can only write the chosen servers and never delete omissions.
    public async Task<McpConfigurationImportResult> ImportSunderConfigurationFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new McpManagementOperationException("Select an existing MCP configuration file.");
        }

        using var document = await McpConfigurationSourceReader.ReadAsync(filePath, cancellationToken).ConfigureAwait(false);
        var servers = await serverCatalog.ListServersAsync(cancellationToken).ConfigureAwait(false);
        var batch = Prepare(filePath, document.RootElement, servers,
            McpConfigurationImportOptions.SunderManaged(GetCanonicalSourceUri(filePath)), cancellationToken);
        await serverCatalog.ApplyBatchAsync(batch.Writes, batch.Deletes, cancellationToken).ConfigureAwait(false);
        return batch.Result;
    }

    private PreparedFile Prepare(string filePath, JsonElement root, IReadOnlyList<ConfiguredMcpServerRecord> servers,
        McpConfigurationImportOptions options, CancellationToken cancellationToken)
    {
        var parsedFile = McpConfigurationFileParser.Parse(root, filePath, Path.GetFileNameWithoutExtension(filePath));
        var skipped = parsedFile.SkippedCount;
        var warnings = new List<string>(parsedFile.Warnings);
        var existingByName = servers.ToDictionary(server => server.Name, StringComparer.OrdinalIgnoreCase);
        var sourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var writes = new List<McpServerCatalogWrite>();
        var normalizedGroups = parsedFile.Servers
            .Select(server => (Server: server, NormalizedName: serverCatalog.NormalizeServerName(server.Name)))
            .GroupBy(item => item.NormalizedName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var group in normalizedGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.Count() > 1)
            {
                skipped += group.Count();
                warnings.Add($"Skipped MCP servers from {Path.GetFileName(filePath)} because their names collide as normalized name '{group.Key}'.");
                continue;
            }

            var (discovered, normalizedName) = group.Single();
            try
            {
                var sourceName = string.IsNullOrWhiteSpace(discovered.Name) ? normalizedName : discovered.Name.Trim();
                sourceNames.Add(sourceName);
                existingByName.TryGetValue(normalizedName, out var existing);
                if (options.IsExternallyManaged && existing is not null && !CanUpdateManagedServer(existing, options))
                {
                    skipped++;
                    warnings.Add($"Skipped MCP server '{discovered.Name}' from {Path.GetFileName(filePath)} because an MCP server named '{normalizedName}' already exists outside this Sunder config source.");
                    continue;
                }

                var importHash = options.IsExternallyManaged ? ComputeImportHash(normalizedName, discovered.Json) : null;
                if (options.IsExternallyManaged
                    && existing is not null
                    && string.Equals(existing.LastImportedHash, importHash, StringComparison.OrdinalIgnoreCase)
                    && CanUpdateManagedServer(existing, options))
                {
                    continue;
                }

                var parsed = McpConfigurationDocument.Parse(
                    existing?.ServerId ?? Guid.NewGuid().ToString("N"),
                    normalizedName,
                    discovered.Json,
                    existing);
                var server = options.IsExternallyManaged
                    ? parsed.Server with
                    {
                        SourceKind = options.SourceKind,
                        SourceUri = options.SourceUri,
                        SourceName = sourceName,
                        LastImportedHash = importHash,
                        IsExternallyManaged = true,
                    }
                    : parsed.Server;
                writes.Add(new McpServerCatalogWrite(server, parsed.Headers, parsed.EnvironmentVariables,
                    ExpectedRevision: parsed.ExpectedRevision));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skipped++;
                warnings.Add($"Skipped MCP server '{discovered.Name}' from {Path.GetFileName(filePath)}: {ex.Message}");
            }
        }

        var deletedServerIds = Array.Empty<string>();
        if (options.DeleteMissingFromSource
            && options.SourceUri is not null
            && skipped == 0)
        {
            deletedServerIds = FindMissingManagedServerIds(servers, options, sourceNames);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(writes, deletedServerIds, new(writes.Count, skipped, warnings.ToArray()), parsedFile.MissingCredentials);
    }

    private static string[] FindMissingManagedServerIds(
        IReadOnlyList<ConfiguredMcpServerRecord> servers,
        McpConfigurationImportOptions options,
        ISet<string> sourceNames)
    {
        var deletedIds = new List<string>();
        foreach (var server in servers)
        {
            if (!server.IsExternallyManaged
                || !string.Equals(server.SourceKind, options.SourceKind, StringComparison.OrdinalIgnoreCase)
                || !SourceUriEquals(server.SourceUri, options.SourceUri))
            {
                continue;
            }

            var sourceName = string.IsNullOrWhiteSpace(server.SourceName) ? server.Name : server.SourceName;
            if (!sourceNames.Contains(sourceName))
            {
                deletedIds.Add(server.ServerId);
            }
        }

        return [.. deletedIds];
    }

    private static string ComputeImportHash(string normalizedName, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(normalizedName + "\n" + json);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static bool CanUpdateManagedServer(ConfiguredMcpServerRecord existing, McpConfigurationImportOptions options)
        => existing.IsExternallyManaged
           && string.Equals(existing.SourceKind, options.SourceKind, StringComparison.OrdinalIgnoreCase)
           && SourceUriEquals(existing.SourceUri, options.SourceUri);

    private static bool SourceUriEquals(string? left, string? right)
        => string.Equals(left, right, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string GetCanonicalSourceUri(string filePath)
        => Path.GetFullPath(filePath);

    private static IEnumerable<string> EnumerateCommonConfigurationPaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            yield break;
        }

        yield return Path.Combine(home, ".config", "opencode", "opencode.json");
        yield return Path.Combine(home, ".config", "opencode", "opencode.jsonc");
        yield return Path.Combine(home, ".cursor", "mcp.json");
        yield return Path.Combine(home, ".claude", "mcp.json");
        yield return Path.Combine(home, "Library", "Application Support", "Claude", "claude_desktop_config.json");
        yield return Path.Combine(home, "AppData", "Roaming", "Claude", "claude_desktop_config.json");
    }

    private sealed record McpConfigurationImportOptions(
        string? SourceKind,
        string? SourceUri,
        bool IsExternallyManaged,
        bool DeleteMissingFromSource)
    {
        public static McpConfigurationImportOptions Manual { get; } = new(null, null, IsExternallyManaged: false, DeleteMissingFromSource: false);

        public static McpConfigurationImportOptions SunderManaged(string sourceUri)
            => new(SunderConfigurationSourceKind, sourceUri, IsExternallyManaged: true, DeleteMissingFromSource: true);
    }

    private sealed record PreparedFile(IReadOnlyList<McpServerCatalogWrite> Writes, string[] Deletes,
        McpConfigurationImportResult Result, bool MissingCredentials);

    private sealed class Scan
    {
        private readonly List<(ImportCandidate, McpServerCatalogWrite)> _entries = [];
        private int _skipped;
        private bool _missingCredentials;

        internal void Add(string source, PreparedFile batch)
        {
            _skipped += batch.Result.SkippedCount;
            _missingCredentials |= batch.MissingCredentials;
            foreach (var write in batch.Writes)
            {
                // Only the normalized machine name and source label are safe
                // for the review. Parsed values and raw diagnostics stay here.
                var name = write.Server.Name;
                if (_entries.Count >= 2048 || name.Length > 256 || source.Length > 512)
                    throw new McpManagementOperationException("The MCP configuration is too large to review. Choose a smaller file.");
                _entries.Add((new(name, name, source, write.ExpectedRevision is not null), write));
            }
        }

        internal ImportPreview Publish(PendingImport<McpServerCatalogWrite> pending, Guid id)
            => pending.Publish(id, _entries, _skipped, _missingCredentials);
    }
}
