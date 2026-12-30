using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using System.Text;
using System.Text.Json;

namespace Sunder.Package.Agent.Tools.Files;

internal static class FileReadHandler
{
    private const int MaximumPageBytes = 50 * 1024;
    private const int MaximumLineCharacters = 2000;
    private const int MaximumCandidates = 5;
    public static async Task<FileReadToolResult> ExecuteAsync(
        FileExecutionTarget target,
        AgentExecutionTargetContext context,
        AgentToolRequest request,
        CancellationToken cancellationToken)
    {
        if (!FileToolArguments.TryParseRead(request.ArgumentsJson, out var args, out var error))
        {
            return new FileReadToolResult(
                FileToolResult.Error(request.ToolId, error!, "files-arguments-invalid"),
                IsDirectory: false);
        }

        var acceptMedia = args.Offset is null && args.Limit is null && args.NearText is null
            && FilesExecutionFacets.SupportsFacet(target, AgentExecutionFacetIds.MediaFileRead);
        var result = await target.Service.ReadFileAsync(new()
        {
            Context = context,
            Request = new() { Path = args.Path, Offset = acceptMedia ? null : args.EffectiveOffset, Limit = args.EffectiveLimit },
        }, cancellationToken);
        if (acceptMedia && result.IsError && result.ErrorCode == AgentFileReadErrorCodes.MediaAvailable)
        {
            if (!result.WasTruncated && !result.IsDirectory && ReadAttachmentType(result.Content) is { } mime)
                return new(FileToolResult.Success(request.ToolId, $"Read {result.Path}", $"Attached {mime} from {result.Path}.",
                    FileToolResult.BackendId(target), structuredPayloadJson: result.Content), false);
            return new(FileToolResult.Error(request.ToolId, "The execution target returned an invalid media attachment.", AgentFileReadErrorCodes.ReadFailed), false);
        }
        if (result.IsError)
        {
            return new FileReadToolResult(FileToolResult.ReadError(request.ToolId, result), IsDirectory: false);
        }
        if (args.NearText is not null && result.IsDirectory)
            return new(FileToolResult.Error(request.ToolId, "`nearText` requires a regular text file.", "read-text-file-required"), true);

        var supportsRangedRead = FilesExecutionFacets.SupportsFacet(
            target,
            AgentExecutionFacetIds.RangedFileRead);
        var page = FormatPage(result, args, supportsRangedRead);
        if (page.RangeOutsideFile)
            return new FileReadToolResult(FileToolResult.Error(request.ToolId,
                $"Line offset {args.EffectiveOffset} is outside the file.", AgentFileReadErrorCodes.RangeOutsideFile), result.IsDirectory);
        return new FileReadToolResult(
            FileToolResult.Success(request.ToolId, $"Read {result.Path}", page.Content, FileToolResult.BackendId(target), page.WasTruncated),
            IsDirectory: result.IsDirectory);
    }

    private static string? ReadAttachmentType(string payload)
    {
        if (payload.Length > AgentToolMedia.MaximumBase64Length + 512) return null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() == AgentToolMedia.EnvelopeType
                && root.TryGetProperty("mediaType", out var mime) && mime.ValueKind == JsonValueKind.String
                && AgentToolMedia.FileName(mime.GetString()) is not null ? mime.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // Bound model-visible output even for older or nonconforming execution targets.
    // This is a display page only, never a mutation snapshot.
    private static (string Content, bool WasTruncated, bool RangeOutsideFile) FormatPage(AgentFileReadResult result, FileReadArgs args, bool ranged)
    {
        using var reader = new StringReader(result.Content);
        if (!ranged)
        {
            for (var index = 1; index < args.EffectiveOffset; index++)
                if (reader.ReadLine() is null)
                    return result.WasTruncated
                        ? ("[Read incomplete; the legacy target did not return the requested range. Narrow the range or use grep; do not infer omitted content.]", true, false)
                        : (string.Empty, false, true);
            if (args.EffectiveOffset > 1 && reader.Peek() < 0 && !result.WasTruncated)
                return (string.Empty, false, true);
        }
        var content = new StringBuilder();
        var fragment = args.NearText;
        var words = fragment?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        var candidates = new List<(int Score, string Line)>();
        var count = 0;
        var bytes = 0;
        var shortened = false;
        var bounded = false;
        while (count < args.EffectiveLimit)
        {
            var line = reader.ReadLine();
            // Ranged payloads join selected lines without a final separator.
            // Metadata distinguishes a final empty selected line from no line.
            if (line is null)
            {
                if (!ranged || result.EndLine is null || result.EndLine < (long)args.EffectiveOffset + count) break;
                line = string.Empty;
            }
            if (line.Length > MaximumLineCharacters)
            {
                var length = MaximumLineCharacters;
                if (char.IsHighSurrogate(line[length - 1])) length--;
                line = line[..length] + " [line shortened; use grep]";
                shortened = true;
            }
            var rendered = result.IsDirectory ? line : $"{(long)args.EffectiveOffset + count}: {line}";
            var lineBytes = Encoding.UTF8.GetByteCount(rendered) + Environment.NewLine.Length;
            if (bytes + lineBytes > MaximumPageBytes - 512) { bounded = true; break; }
            if (fragment is null)
            {
                if (count > 0) content.AppendLine();
                content.Append(rendered);
            }
            else
            {
                var score = line.Contains(fragment, StringComparison.OrdinalIgnoreCase)
                    ? words.Length + 1
                    : words.Count(word => line.Contains(word, StringComparison.OrdinalIgnoreCase));
                if (score * 2 >= words.Length) candidates.Add((score, rendered));
            }
            bytes += lineBytes;
            count++;
        }
        var more = bounded || reader.Peek() >= 0;
        var end = (long)args.EffectiveOffset + count - 1;
        var incomplete = result.WasTruncated || more || shortened;
        if (fragment is not null) AppendCandidateLines(content, candidates);
        if (incomplete)
        {
            if (content.Length > 0) content.AppendLine();
            var noun = result.IsDirectory ? "entries" : "lines";
            var verb = args.NearText is null ? "shown" : "searched";
            content.Append($"[Read incomplete; {verb} {count} {noun} starting at {args.EffectiveOffset}");
            if (result.TotalLines is { } total) content.Append($" of {total}");
            content.Append(". ");
            if (count > 0 && (more || result.TotalLines > end || result.TotalLines is null && count >= args.EffectiveLimit))
                content.Append($"Continue with offset={end + 1} and limit={args.EffectiveLimit}. ");
            content.Append("Output is bounded to 50 KiB; shortened lines are not complete text. Narrow the range or use grep; do not infer omitted content.]");
        }
        return (content.ToString(), incomplete || candidates.Count > MaximumCandidates, false);
    }

    // Rank only the numbered lines already returned by this governed read.
    // An edit's mutation snapshot is never used for model-visible suggestions.
    private static void AppendCandidateLines(StringBuilder page, List<(int Score, string Line)> candidates)
    {
        page.Append(candidates.Count == 0
            ? "No candidate lines in this read page. Read without nearText to inspect the page."
            : $"Candidate lines in this read page ({Math.Min(MaximumCandidates, candidates.Count)} of {candidates.Count}):");
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.Score).Take(MaximumCandidates))
            page.AppendLine().Append(candidate.Line);
    }
}

internal sealed record FileReadToolResult(AgentToolResult Result, bool IsDirectory);
