using System.Text.Json;

namespace Sunder.Package.Agent.Provider.Shared;

internal static class ProviderErrorDiagnosticExtractor
{
    // A duplicate code could silently replace a rejection with retry advice.
    internal static readonly JsonDocumentOptions ErrorOptions = new() { AllowDuplicateProperties = false };

    public static string? Extract(string? payload) => Extract(payload, depth: 0);

    private static string? Extract(string? payload, int depth)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return payload;
        }

        // Never fall back to scanning the whole body of a damaged response.
        // In particular, an echoed prompt may contain plausible retry advice.
        var first = payload.TrimStart()[0];
        if (first is not ('{' or '[' or '"'))
        {
            var start = payload.IndexOf('{');
            if (start < 0) return payload;
            var end = payload.LastIndexOf('}');
            if (end <= start) return string.Empty;
            payload = payload[start..(end + 1)];
        }

        if (depth > 2) return string.Empty;
        try
        {
            using var document = JsonDocument.Parse(payload, ErrorOptions);
            var root = document.RootElement;
            return root.ValueKind switch
            {
                JsonValueKind.String => Extract(root.GetString(), depth + 1),
                JsonValueKind.Object => FromErrorFields(root, depth),
                _ => string.Empty,
            };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // GetString can reject an unpaired surrogate after parsing succeeded.
            return string.Empty;
        }
    }

    public static string FromErrorFields(JsonElement root) => FromErrorFields(root, 0);

    private static string FromErrorFields(JsonElement root, int depth)
        => string.Join(": ", new[]
        {
            GetNestedString(root, "response", "error", "code"),
            Extract(GetNestedString(root, "response", "error", "message"), depth + 1),
            GetNestedString(root, "response", "error", "type"),
            GetNestedString(root, "response", "incomplete_details", "reason"),
            GetNestedString(root, "error", "code"),
            Extract(GetNestedString(root, "error", "message"), depth + 1),
            GetNestedString(root, "error", "type"),
            GetNestedString(root, "error", "param"),
            GetNestedString(root, "code"),
            Extract(GetNestedString(root, "message"), depth + 1),
            GetNestedString(root, "type"),
            Extract(GetNestedString(root, "detail"), depth + 1),
            Extract(GetNestedString(root, "error"), depth + 1),
        }.Where(value => !string.IsNullOrWhiteSpace(value)));

    internal static string? GetNestedString(JsonElement element, params string[] path)
    {
        foreach (var segment in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
            {
                return null;
            }
        }

        if (element.ValueKind != JsonValueKind.String) return null;
        try { return element.GetString(); }
        catch (InvalidOperationException) { return null; }
    }
}
