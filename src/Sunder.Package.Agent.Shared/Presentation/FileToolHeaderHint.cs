using System.Text.Json;

namespace Sunder.Package.Agent.Shared.Presentation;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class FileToolHeaderHint
{
    internal static string? FromArguments(string? toolId, string? argumentsJson)
    {
        var shell = toolId == "shell";
        if ((!shell && !string.Equals(toolId, "write", StringComparison.OrdinalIgnoreCase)) || string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var hint = document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(shell ? "command" : "path", out var path) && path.ValueKind == JsonValueKind.String
                ? BoundPath(path.GetString()) : null;
            // Only a host observation may occupy the status prefix in a compact header.
            return shell && hint?.StartsWith("shell:", StringComparison.Ordinal) == true ? BoundPath("$ " + hint) : hint;
        }
        catch (JsonException) { return null; }
    }

    internal static string? BoundPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var text = new string(path.Take(241).Select(character => char.IsControl(character) ? ' ' : character).ToArray()).Trim();
        if (text.Length > 240) return text[..(char.IsHighSurrogate(text[236]) ? 236 : 237)] + "...";
        return text.Length != 0 && char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }
}
