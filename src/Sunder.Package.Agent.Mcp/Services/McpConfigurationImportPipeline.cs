using System.Text.Json;
using Sunder.Package.Agent.Shared.Importing;

namespace Sunder.Package.Agent.Mcp.Services;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class McpConfigurationSourceReader
{
    internal const int MaxDocumentBytes = 2 * 1024 * 1024;
    internal const int MaxJsonDepth = 32;

    internal static JsonDocument Parse(string json)
    {
        try
        {
            return JsonDocument.Parse(json.StartsWith('\uFEFF') ? json[1..] : json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = MaxJsonDepth,
            });
        }
        catch (JsonException exception)
        {
            throw new McpManagementOperationException(
                "The MCP configuration file contains invalid JSON.",
                exception);
        }
    }
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Worker)]
internal static class McpConfigurationFileReader
{
    internal static async Task<JsonDocument> ReadAsync(string filePath, CancellationToken cancellationToken)
    {
        string json;
        try
        {
            json = await BoundedImportIO.ReadUtf8FileAsync(filePath, McpConfigurationSourceReader.MaxDocumentBytes,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            throw new McpManagementOperationException(
                $"Could not read '{Path.GetFileName(filePath)}'. Check that it is a regular, readable UTF-8 file up to 2 MiB.", error);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return McpConfigurationSourceReader.Parse(json);
    }
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class McpJsonShapeValidator
{
    public static void RejectDuplicateProperties(JsonElement root)
        => Visit(root, depth: 0);

    private static void Visit(JsonElement value, int depth)
    {
        if (depth > McpConfigurationSourceReader.MaxJsonDepth)
        {
            throw new McpManagementOperationException(
                $"MCP JSON exceeds the {McpConfigurationSourceReader.MaxJsonDepth}-level depth limit.");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new McpManagementOperationException(
                        "MCP JSON contains duplicate or case-colliding property names.");
                }

                Visit(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                Visit(item, depth + 1);
            }
        }
    }
}

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal sealed record McpServerCatalogWrite(
    ConfiguredMcpServerRecord Server,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    bool RetainMissingSecretValues = false,
    McpServerRevision? ExpectedRevision = null);
