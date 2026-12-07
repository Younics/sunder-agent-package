using System.Text;
using System.Text.Json;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;

namespace Sunder.Package.Agent.Tools.Web.Backends;

internal static class StructuredWebSearchResults
{
    internal static WebSearchBackendResult Normalize(string backend, string query, int maxResults,
        JsonElement? rows, string snippetField)
    {
        var name = WebSearchFailure.Name(backend);
        if (rows is not { ValueKind: JsonValueKind.Array } results || results.GetArrayLength() > 128)
            throw new InvalidDataException($"{name} returned an invalid results array.");
        maxResults = Math.Clamp(maxResults, 1, ExaWebSearchBackend.MaximumResultCount);
        var sources = new List<AgentToolSourceItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var content = new StringBuilder();
        var wasTruncated = false;
        foreach (var result in results.EnumerateArray())
        {
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("url", out var urlElement)
                || urlElement.ValueKind != JsonValueKind.String || urlElement.GetString() is not { Length: <= 2048 } url
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || uri.UserInfo.Length != 0)
                throw new InvalidDataException($"{name} returned an invalid source URL.");

            var title = ReadOptionalString(result, "title");
            if (string.IsNullOrWhiteSpace(title)) title = uri.Host;
            if (title.Length > 512)
            {
                title = title[..512];
                wasTruncated = true;
            }
            var snippet = new StringBuilder();
            if (snippetField == "excerpts")
            {
                if (!result.TryGetProperty(snippetField, out var excerpts) || excerpts.ValueKind != JsonValueKind.Array
                    || excerpts.GetArrayLength() > 128)
                    throw new InvalidDataException($"{name} returned invalid excerpts.");
                foreach (var excerpt in excerpts.EnumerateArray())
                {
                    if (excerpt.ValueKind != JsonValueKind.String) throw new InvalidDataException($"{name} returned an invalid excerpt.");
                    if (snippet.Length != 0) AppendBounded(snippet, "\n\n", 4096, ref wasTruncated);
                    AppendBounded(snippet, excerpt.GetString()!, 4096, ref wasTruncated);
                }
            }
            else
            {
                AppendBounded(snippet, ReadOptionalString(result, snippetField) ?? "", 4096, ref wasTruncated);
            }
            if (sources.Count >= maxResults || !seen.Add(uri.AbsoluteUri)) continue;
            sources.Add(new AgentToolSourceItem { Title = title, Url = uri.AbsoluteUri, Snippet = snippet.Length == 0 ? null : snippet.ToString() });
            AppendBounded(content, $"Title: {title}\nURL: {uri.AbsoluteUri}\n{snippet}\n\n",
                ExaWebSearchBackend.MaximumDisplayChars, ref wasTruncated);
        }
        var text = content.ToString().TrimEnd();
        return new WebSearchBackendResult(
            sources.Count == 0 ? $"{name} returned no web search results" : $"Fetched {name} web search results for '{query}'",
            JsonSerializer.Serialize(new { query, backend, content = text, sources, wasTruncated }),
            sources, wasTruncated, backend, text);
    }

    internal static JsonElement? Property(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var property) ? property : null;

    private static string? ReadOptionalString(JsonElement item, string field)
    {
        if (!item.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString()
            : throw new InvalidDataException($"Invalid search result {field}.");
    }

    private static void AppendBounded(StringBuilder builder, string value, int maximum, ref bool truncated)
    {
        var count = Math.Min(value.Length, maximum - builder.Length);
        builder.Append(value.AsSpan(0, count));
        truncated |= count != value.Length;
    }
}
