using System.Text;
using System.Text.Json;
using AvaloniaEdit.Rendering;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Mcp;

[SunderPackageCodeRole(SunderPackageCodeRole.App)]
internal sealed class McpEditorSecretMask : VisualLineElementGenerator
{
    private int[] _offsets = [];

    public void Update(string text, McpEditorDocument? document)
    {
        if (document == null || (document.SavedEnvironment.Length == 0 && document.SavedHeaders.Length == 0))
        {
            _offsets = [];
            return;
        }
        _offsets = FindValues(text, (section, key, value) => value.Length == 0
            && (section == "env" ? document.SavedEnvironment : document.SavedHeaders).Contains(key, StringComparer.OrdinalIgnoreCase))
            .Select(span => span.Start + 1).ToArray();
    }

    public override int GetFirstInterestedOffset(int startOffset)
    {
        var index = Array.BinarySearch(_offsets, startOffset);
        if (index < 0) index = ~index;
        return index < _offsets.Length && _offsets[index] < CurrentContext.VisualLine.LastDocumentLine.EndOffset
            ? _offsets[index] : -1;
    }

    // Both sides of the decoration map to the same insertion point between the JSON quotes.
    public override VisualLineElement ConstructElement(int offset) => new FormattedTextElement("***", 0);

    // Track complete tokens through individual text edits. A half-written property earlier in
    // the document must not prevent cleanup of a submitted credential later in the buffer.
    internal sealed class Submission(string text, ParsedMcpServerConfiguration submitted)
    {
        private readonly List<(int Start, int Length)> _unchanged = SubmittedSpans(text, submitted);

        internal void ApplyEdit(string before, string after)
        {
            if (_unchanged.Count == 0) return;
            var prefix = 0;
            while (prefix < Math.Min(before.Length, after.Length) && before[prefix] == after[prefix]) prefix++;
            var end = before.Length;
            var delta = after.Length - before.Length;
            while (end > prefix && end + delta > prefix && before[end - 1] == after[end + delta - 1]) end--;
            for (var i = _unchanged.Count - 1; i >= 0; i--)
            {
                var span = _unchanged[i];
                if (span.Start >= end) _unchanged[i] = (span.Start + delta, span.Length);
                else if (span.Start + span.Length > prefix) _unchanged.RemoveAt(i);
            }
        }

        internal string Redact(string draft)
        {
            var result = new StringBuilder(draft);
            foreach (var span in SubmittedSpans(draft, submitted).Union(_unchanged).OrderByDescending(span => span.Start))
                result.Remove(span.Start + 1, span.Length - 2);
            return result.ToString();
        }

        private static List<(int Start, int Length)> SubmittedSpans(string draft, ParsedMcpServerConfiguration submitted)
            => FindValues(draft, (section, key, value) =>
                (section == "env" ? submitted.EnvironmentVariables : submitted.Headers).TryGetValue(key, out var replacement)
                && string.Equals(value.Trim(), replacement, StringComparison.Ordinal));
    }

    private static List<(int Start, int Length)> FindValues(string text, Func<string, string, string, bool> matches)
    {
        List<(int, int)> spans = [];
        if (text.Length > McpConfigurationSourceReader.MaxDocumentBytes) return spans;
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = McpConfigurationSourceReader.MaxJsonDepth,
        });
        string? section = null, key = null;
        int byteOffset = 0, charOffset = 0;
        try
        {
            while (reader.Read())
            {
                if (reader.CurrentDepth == 1)
                {
                    if (reader.TokenType == JsonTokenType.PropertyName)
                    {
                        section = reader.GetString() is "env" or "headers" ? reader.GetString() : null;
                        key = null;
                    }
                    else if (reader.TokenType != JsonTokenType.StartObject) section = null;
                }
                if (section == null || reader.CurrentDepth != 2) continue;
                if (reader.TokenType == JsonTokenType.PropertyName) key = reader.GetString()?.Trim();
                else if (reader.TokenType == JsonTokenType.String && key != null && matches(section, key, reader.GetString()!))
                {
                    var start = (int)reader.TokenStartIndex;
                    charOffset += Encoding.UTF8.GetCharCount(bytes.AsSpan(byteOffset, start - byteOffset));
                    var length = Encoding.UTF8.GetCharCount(bytes.AsSpan(start, (int)reader.BytesConsumed - start));
                    spans.Add((charOffset, length));
                    byteOffset = start;
                }
            }
        }
        catch (JsonException) { /* The user may still be typing. Only complete string tokens can be masked. */ }
        return spans;
    }
}
