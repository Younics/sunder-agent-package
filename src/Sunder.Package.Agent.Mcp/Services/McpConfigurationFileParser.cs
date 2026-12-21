using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sunder.Package.Agent.Mcp.Services;

internal sealed record DiscoveredMcpServer(string Name, string Json);

internal sealed record McpConfigurationFileParseResult(
    IReadOnlyList<DiscoveredMcpServer> Servers,
    int SkippedCount,
    IReadOnlyList<string> Warnings,
    bool MissingCredentials);

internal static class McpConfigurationFileParser
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static McpConfigurationFileParseResult Parse(JsonElement root, string sourcePath, string? defaultName)
    {
        McpJsonShapeValidator.RejectDuplicateProperties(root);
        var servers = new List<DiscoveredMcpServer>();
        var warnings = new List<string>();
        var missingCredentials = false;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new(servers, 0, warnings, false);
        }

        var foundWrapper = false;
        foreach (var propertyName in new[] { "mcp", "mcpServers", "servers" })
        {
            if (!root.TryGetProperty(propertyName, out var map) || map.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foundWrapper = true;
            if (propertyName == "mcp" && map.TryGetProperty("servers", out var nested)
                && nested.ValueKind == JsonValueKind.Object && !LooksLikeBareServerObject(nested))
            {
                // Native OpenCode V2. Its sibling fields (such as timeout) are settings, not servers.
                map = nested;
            }
            foreach (var entry in map.EnumerateObject())
                AddServer(entry.Name, entry.Value);
        }

        if (!foundWrapper && LooksLikeBareServerObject(root) && !string.IsNullOrWhiteSpace(defaultName))
        {
            AddServer(defaultName, root);
        }

        return new(servers, warnings.Count, warnings, missingCredentials);

        void AddServer(string name, JsonElement entry)
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"Skipped MCP server '{name}' from {Path.GetFileName(sourcePath)} because its value is not an object.");
            }
            else if (TryBuildServerJson(name, entry, out var json, out var error, out var unresolved))
            {
                servers.Add(new(name, json));
            }
            else
            {
                missingCredentials |= unresolved;
                warnings.Add($"Skipped MCP server '{name}' from {Path.GetFileName(sourcePath)}: {error}");
            }
        }
    }

    private static bool TryBuildServerJson(string name, JsonElement source, out string json, out string? error, out bool unresolved)
    {
        json = string.Empty;
        error = null;
        unresolved = false;
        foreach (var section in new[] { "env", "environment", "headers", "oauth" })
        {
            if (source.TryGetProperty(section, out var entries) && entries.ValueKind == JsonValueKind.Object
                && entries.EnumerateObject().Any(entry => entry.Value.ValueKind == JsonValueKind.String
                    && IsUnresolvedReference(entry.Value.GetString()!)))
            {
                unresolved = true;
                error = $"'{section}' contains an unresolved credential reference. Enter its value in Sunder settings.";
                return false;
            }
        }
        var type = ReadString(source, "type")?.Trim().ToLowerInvariant();
        var enabled = ReadBool(source, "enabled") ?? !(ReadBool(source, "disabled") ?? false);
        if (type is "local" or "stdio" || source.TryGetProperty("command", out _))
        {
            var commandParts = ReadCommandParts(source);
            if (commandParts.Length == 0)
            {
                error = "local server is missing a command.";
                return false;
            }

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "local",
                ["enabled"] = enabled,
                ["command"] = commandParts,
                ["displayName"] = ReadString(source, "displayName") ?? ReadString(source, "name") ?? name,
            };
            AddIfNotNull(payload, "env", ReadStringMap(source, "env") ?? ReadStringMap(source, "environment"));
            AddIfNotNull(payload, "workingDirectory", ReadString(source, "workingDirectory") ?? ReadString(source, "cwd"));
            AddIfNotNull(payload, "description", ReadString(source, "description"));
            CopyTimeouts(source, payload);
            json = Serialize(payload);
            return true;
        }

        if (type is "remote" or "sse" or "http" or "streamable-http" || source.TryGetProperty("url", out _))
        {
            var url = ReadString(source, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                error = "remote server is missing a url.";
                return false;
            }

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "remote",
                ["enabled"] = enabled,
                ["url"] = url.Trim(),
                ["displayName"] = ReadString(source, "displayName") ?? ReadString(source, "name") ?? name,
            };
            AddIfNotNull(payload, "headers", ReadStringMap(source, "headers"));
            AddIfNotNull(payload, "oauth", ReadOAuth(source));
            AddIfNotNull(payload, "description", ReadString(source, "description"));
            CopyTimeouts(source, payload);
            json = Serialize(payload);
            return true;
        }

        error = "server is neither local nor remote.";
        return false;
    }

    private static string[] ReadCommandParts(JsonElement source)
    {
        if (!source.TryGetProperty("command", out var command))
        {
            return [];
        }

        var parts = new List<string>();
        if (command.ValueKind == JsonValueKind.Array)
        {
            parts.AddRange(command.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                .Select(item => item.GetString()!.Trim()));
        }
        else if (command.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(command.GetString()))
        {
            parts.Add(command.GetString()!.Trim());
        }

        if (source.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array)
        {
            parts.AddRange(args.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                .Select(item => item.GetString()!.Trim()));
        }

        return [.. parts];
    }

    private static Dictionary<string, string>? ReadStringMap(JsonElement source, string propertyName)
    {
        if (!source.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = value.EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString()))
            .ToDictionary(property => property.Name, property => property.Value.GetString()!.Trim(), StringComparer.OrdinalIgnoreCase);
        return result.Count == 0 ? null : result;
    }

    private static object? ReadOAuth(JsonElement source)
        => !source.TryGetProperty("oauth", out var oauth)
            ? null
            : oauth.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Object => JsonSerializer.Deserialize<Dictionary<string, object?>>(oauth.GetRawText(), SerializerOptions),
                _ => null,
            };

    private static string? ReadString(JsonElement source, string propertyName)
        => source.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? ReadBool(JsonElement source, string propertyName)
        => source.TryGetProperty(propertyName, out var value)
            ? value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    private static void CopyTimeouts(JsonElement source, Dictionary<string, object?> payload)
    {
        foreach (var property in new[] { "timeout", "discoveryTimeout", "toolTimeout" })
            if (source.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number)
                payload.Add(property, value);
    }

    private static void AddIfNotNull(IDictionary<string, object?> target, string key, object? value)
    {
        if (value is not null)
        {
            target[key] = value;
        }
    }

    private static bool IsUnresolvedReference(string value)
        => value.Contains("{env:", StringComparison.Ordinal) || value.Contains("{file:", StringComparison.Ordinal)
            || value.Contains("${", StringComparison.Ordinal);

    private static bool LooksLikeBareServerObject(JsonElement root)
        => ReadString(root, "type") != null || ReadString(root, "url") != null
            || root.TryGetProperty("command", out var command) && command.ValueKind is JsonValueKind.String or JsonValueKind.Array;

    private static string Serialize(object value) => JsonSerializer.Serialize(value, SerializerOptions);
}
