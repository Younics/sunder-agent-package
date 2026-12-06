using System.Text.Json;

namespace Sunder.Package.Agent.Mcp.Services;

internal static class McpServerRecordSerializer
{
    internal const string DocumentSchemaId = "younics.ai.agent.mcp.server-record";
    internal const int DocumentSchemaVersion = 1;

    public static string Serialize(ConfiguredMcpServerRecord server)
        => JsonSerializer.Serialize(new McpServerDocument(
            DocumentSchemaId,
            DocumentSchemaVersion,
            server));

    public static McpServerDeserializeResult Deserialize(
        string payload,
        Func<string?, string> normalizeName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (payload.Length > McpConfigurationSourceReader.MaxDocumentBytes)
            {
                return new(null, "Stored MCP server metadata exceeds the size limit.");
            }

            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                MaxDepth = McpConfigurationSourceReader.MaxJsonDepth,
            });
            McpJsonShapeValidator.RejectDuplicateProperties(document.RootElement);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new(null, "Stored MCP server metadata is not a JSON object.");
            }

            var root = document.RootElement;
            var hasSchemaId = root.TryGetProperty(nameof(McpServerDocument.DocumentSchemaId), out var schemaId);
            var hasSchemaVersion = root.TryGetProperty(nameof(McpServerDocument.DocumentSchemaVersion), out var schemaVersion);
            var hasServer = root.TryGetProperty(nameof(McpServerDocument.Server), out var serverDocument);
            if (!hasSchemaId
                || !hasSchemaVersion
                || !hasServer
                || schemaId.ValueKind != JsonValueKind.String
                || !string.Equals(schemaId.GetString(), DocumentSchemaId, StringComparison.Ordinal)
                || schemaVersion.ValueKind != JsonValueKind.Number
                || !schemaVersion.TryGetInt32(out var version)
                || version != DocumentSchemaVersion
                || serverDocument.ValueKind != JsonValueKind.Object)
            {
                return new(null, "Stored MCP server metadata has an unsupported or missing document schema identity.");
            }
            root = serverDocument;

            var serverId = ReadString(root, "ServerId") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(serverId))
            {
                return new(null, "Stored MCP server metadata is missing ServerId.");
            }

            var name = normalizeName(ReadString(root, "Name"));
            var displayName = ReadString(root, "DisplayName");
            var commandParts = ReadStringArray(root, "CommandParts");
            var headerNames = ReadStringArray(root, "HeaderNames");

            var server = new ConfiguredMcpServerRecord
            {
                PersistenceVersion = ReadInt(root, "PersistenceVersion") ?? 0,
                ServerId = serverId,
                Name = name,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? name : displayName.Trim(),
                Description = TrimOrNull(ReadString(root, "Description")),
                IsEnabled = ReadBool(root, "IsEnabled") ?? true,
                TransportType = ReadTransportType(root),
                CommandParts = commandParts,
                WorkingDirectory = TrimOrNull(ReadString(root, "WorkingDirectory")),
                EndpointUrl = TrimOrNull(ReadString(root, "EndpointUrl")),
                TimeoutMilliseconds = ReadInt(root, "TimeoutMilliseconds"),
                DiscoveryTimeoutMilliseconds = ReadInt(root, "DiscoveryTimeoutMilliseconds") ?? ReadInt(root, "TimeoutMilliseconds"),
                ToolTimeoutMilliseconds = ReadInt(root, "ToolTimeoutMilliseconds") ?? ReadInt(root, "TimeoutMilliseconds"),
                HeaderNames = headerNames,
                EnvironmentVariableNames = ReadStringArray(root, "EnvironmentVariableNames"),
                OAuthEnabled = ReadBool(root, "OAuthEnabled") ?? false,
                OAuthScopes = ReadStringArray(root, "OAuthScopes"),
                OAuthClientId = TrimOrNull(ReadString(root, "OAuthClientId")),
                SourceKind = TrimOrNull(ReadString(root, "SourceKind")),
                SourceUri = TrimOrNull(ReadString(root, "SourceUri")),
                SourceName = TrimOrNull(ReadString(root, "SourceName")),
                LastImportedHash = TrimOrNull(ReadString(root, "LastImportedHash")),
                IsExternallyManaged = ReadBool(root, "IsExternallyManaged") ?? false,
                CreatedAtUtc = ReadDateTimeOffset(root, "CreatedAtUtc") ?? DateTimeOffset.UtcNow,
                UpdatedAtUtc = ReadDateTimeOffset(root, "UpdatedAtUtc") ?? DateTimeOffset.UnixEpoch,
            };
            return new(server, null);
        }
        catch (JsonException ex)
        {
            return new(null, $"Stored MCP server metadata is malformed JSON: {ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            return new(null, ex.Message);
        }
    }

    private static string? ReadString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new InvalidDataException($"Stored MCP property '{propertyName}' must be a string.");
    }

    private static bool? ReadBool(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new InvalidDataException($"Stored MCP property '{propertyName}' must be a boolean."),
            }
            : null;

    private static int? ReadInt(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed)
            ? parsed
            : throw new InvalidDataException($"Stored MCP property '{propertyName}' must be an integer.");
    }

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }
        return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var parsed)
            ? parsed
            : throw new InvalidDataException($"Stored MCP property '{propertyName}' must be a timestamp.");
    }

    private static ConfiguredMcpTransportType ReadTransportType(JsonElement root)
    {
        if (root.TryGetProperty("TransportType", out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var enumValue)
            && Enum.IsDefined(typeof(ConfiguredMcpTransportType), enumValue))
        {
            return (ConfiguredMcpTransportType)enumValue;
        }

        throw new InvalidDataException("Stored MCP transport must be a supported numeric transport type.");
    }

    private static string[] ReadStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return [];
        }
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"Stored MCP property '{propertyName}' must be an array.");
        }

        var result = new List<string>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new InvalidDataException($"Stored MCP property '{propertyName}' must contain non-empty strings.");
            }

            var parsed = item.GetString()!.Trim();
            if (!unique.Add(parsed))
            {
                throw new InvalidDataException($"Stored MCP server metadata contains duplicate or case-colliding '{propertyName}' value '{parsed}'.");
            }

            result.Add(parsed);
        }

        return [.. result];
    }

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed record McpServerDeserializeResult(
    ConfiguredMcpServerRecord? Server,
    string? Error);

internal sealed record McpServerDocument(
    string DocumentSchemaId,
    int DocumentSchemaVersion,
    ConfiguredMcpServerRecord Server);
