using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;

namespace Sunder.Package.Agent.Services;

public sealed partial class AgentToolService
{
    internal const string StoredToolImageType = "sunder.stored-tool-image.v1";
    private const string StoredToolMediaType = "sunder.stored-tool-media.v1";
    private const string BrowserFrameType = "sunder.browser-frame.v1";
    private const string BrowserPackage = "younics.ai.agent.tools.browser";

    internal static bool HasCallBoundMedia(AgentToolResult result)
        => IsHostMedia(result.StructuredPayloadJson);

    private static bool IsHostMedia(string? payload)
        => payload is not null
           && (payload.StartsWith("{\"type\":\"" + StoredToolMediaType + "\",", StringComparison.Ordinal)
            || payload.StartsWith("{\"type\":\"" + StoredToolImageType + "\",", StringComparison.Ordinal)
            || payload.StartsWith("{\"type\":\"" + BrowserFrameType + "\",", StringComparison.Ordinal));

    internal static bool IsBrowserFrame(AgentTurnItemRecord item)
        => item is { Kind: AgentTurnItemKind.ToolResult, ToolId: "browser", ToolOwnerPackageId: null or BrowserPackage,
                IsError: false, TextContent.Length: <= 300, StructuredPayloadJson.Length: <= 100 }
            && item.StructuredPayloadJson.StartsWith("{\"type\":\"" + BrowserFrameType + "\",", StringComparison.Ordinal);

    internal static Guid ToolImageOwner(Guid runId, string callId)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes("tool-image\n" + runId + "\n" + callId)).AsSpan(0, 16));

    internal async Task<AgentToolResult> AdoptToolImageAsync(AgentToolResult result, AgentToolExecutionContext context,
        CancellationToken token, string? ownerPackageId = null)
    {
        if (result.StructuredPayloadJson is not { } payload) return result;
        JsonDocument document;
        try { document = JsonDocument.Parse(payload); }
        catch (JsonException) { return result; }
        using var scope = document;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return result;
        if (type.GetString() is StoredToolImageType or StoredToolMediaType or BrowserFrameType)
            throw new InvalidDataException("A tool cannot supply host-owned attachment metadata.");
        var screenshot = type.GetString() == "sunder.tool-image.v1";
        if (!screenshot && type.GetString() != AgentToolMedia.EnvelopeType) return result;
        if (screenshot && payload.Length > 3 * 1024 * 1024) throw new InvalidDataException("Tool image envelope exceeds its byte budget.");
        if (_toolAttachmentStore is null || context.SessionId is not { } session || context.RunId is not { } run || string.IsNullOrWhiteSpace(context.ToolCallId))
            return new(result.ToolId, "Tool media storage unavailable", Content: "The attachment requires session-owned storage.", IsError: true, ErrorCode: "tool-image-unavailable");
        if (root.EnumerateObject().GroupBy(member => member.Name, StringComparer.Ordinal).Any(group => group.Count() != 1)
            || root.EnumerateObject().Count() != (screenshot ? 4 : 5)
            || !root.TryGetProperty("mediaType", out var mediaType) || mediaType.ValueKind != JsonValueKind.String
            || AgentToolMedia.FileName(mediaType.GetString()) is not { } fileName || screenshot && mediaType.GetString() != "image/png"
            || !root.TryGetProperty("bytes", out var data) || data.ValueKind != JsonValueKind.String
            || data.GetString()!.Length > AgentToolMedia.MaximumBase64Length
            || !root.TryGetProperty("sha256", out var digest) || digest.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Invalid tool media envelope.");
        var bytes = data.GetBytesFromBase64();
        if (bytes.Length > AgentToolMedia.MaximumBytes || AgentToolMedia.DetectType(bytes) != mediaType.GetString()
            || Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest.GetString())
            throw new InvalidDataException("Tool media size, type, or hash does not match.");
        if (screenshot)
        {
            var (width, height) = ValidateToolPng(bytes);
            if (ownerPackageId == BrowserPackage && result.ToolId == "browser" && !result.IsError)
            {
                if (session == Guid.Empty || run == Guid.Empty || context.RunRevision is not > 0)
                    throw new InvalidDataException("Browser capture requires a current run.");
                var reference = JsonSerializer.Serialize(new { type = BrowserFrameType, id = Guid.NewGuid() });
                _toolAttachmentStore.RememberBrowserFrame(new(run, session, context.RunRevision.Value),
                    context.ToolCallId, reference, bytes, token);
                var note = result.Content is { Length: > 0 and <= 240 } ? " " + result.Content : "";
                return result with { Content = $"Browser screenshot ({width}×{height}).{note}", StructuredPayloadJson = reference };
            }
            var stored = await _toolAttachmentStore.StoreToolImageAsync(session, ToolImageOwner(run, context.ToolCallId), bytes, token).ConfigureAwait(false);
            return result with { Content = JsonSerializer.Serialize(new { image = "package-view", width, height }),
                StructuredPayloadJson = JsonSerializer.Serialize(new { type = StoredToolImageType, attachment = stored.Metadata }) };
        }
        if (!root.TryGetProperty("structuredContent", out var structured))
            throw new InvalidDataException("Invalid tool media envelope.");
        if (mediaType.GetString() == "image/png") ValidateToolPng(bytes);
        var media = await _toolAttachmentStore.StoreToolMediaAsync(session, ToolImageOwner(run, context.ToolCallId), context.RunRevision,
            new(fileName, mediaType.GetString(), bytes), token).ConfigureAwait(false);
        var caption = string.IsNullOrWhiteSpace(result.Content) ? $"Tool returned {media.Metadata.MediaType}." : result.Content;
        return result with
        {
            Content = media.Reused && result.ToolId == "read" && ownerPackageId == AgentPromptContextHostPolicy.ScopedInstructionPackageId
                ? caption + "\nThe file matches content already stored in this session."
                : caption,
            StructuredPayloadJson = JsonSerializer.Serialize(new { type = StoredToolMediaType, attachment = media.Metadata, structuredContent = structured }),
        };
    }

    internal static (int Width, int Height) ValidateToolPng(byte[] bytes)
    {
        if (bytes.Length is < 57 or > 2 * 1024 * 1024 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8, 4)) != 13 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("Invalid bounded tool PNG.");
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        if (width is < 1 or > 2048 || height is < 1 or > 2048 || (long)width * height > 4 * 1024 * 1024)
            throw new InvalidDataException("Tool image dimensions exceed their budget.");
        var foundData = false; var foundEnd = false;
        for (var offset = 8; offset < bytes.Length;)
        {
            if (bytes.Length - offset < 12) throw new InvalidDataException("Truncated tool PNG.");
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset, 4));
            if (length < 0 || length > bytes.Length - offset - 12) throw new InvalidDataException("Invalid tool PNG chunk.");
            var chunk = bytes.AsSpan(offset + 4, length + 4);
            uint crc = uint.MaxValue;
            foreach (var value in chunk)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            }
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + length + 8, 4))) throw new InvalidDataException("Tool PNG checksum mismatch.");
            if (chunk[..4].SequenceEqual("IDAT"u8)) foundData = true;
            if (chunk[..4].SequenceEqual("IEND"u8))
            {
                if (length != 0 || offset + 12 != bytes.Length) throw new InvalidDataException("Invalid tool PNG end.");
                foundEnd = true;
            }
            offset += length + 12;
        }
        if (!foundData || !foundEnd) throw new InvalidDataException("Incomplete tool PNG.");
        return (width, height);
    }

    internal static AgentAttachmentMetadata? ReadStoredToolImage(string? json)
    {
        if (json is null || (json.Length > 4096 && !json.StartsWith("{\"type\":\"" + StoredToolMediaType + "\",", StringComparison.Ordinal))) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var metadata = document.RootElement.TryGetProperty("type", out var type) && type.GetString() is StoredToolImageType or StoredToolMediaType
                ? document.RootElement.GetProperty("attachment").Deserialize<AgentAttachmentMetadata>() : null;
            if (metadata is not { IsText: false, SizeBytes: >= 1 and <= AgentToolMedia.MaximumBytes,
                StorageRelativePath: { Length: > 0 and <= 1024 }, Sha256: { Length: 64 } }) return null;
            if (type.GetString() == StoredToolImageType)
                return metadata is { MediaType: "image/png", Kind: AgentAttachmentKind.Image, SizeBytes: >= 57 } ? metadata : null;
            return AgentToolMedia.FileName(metadata.MediaType) is not null && metadata.Kind ==
                (metadata.MediaType == "application/pdf" ? AgentAttachmentKind.Pdf : AgentAttachmentKind.Image) ? metadata : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    internal static string? CompactToolMedia(string? payload)
        => ReadStoredToolImage(payload) is { } attachment
            ? JsonSerializer.Serialize(new { type = StoredToolMediaType, attachment, structuredContent = (object?)null })
            : null;

    internal static string? GetStructuredResultText(string? payload, string? caption)
    {
        if (payload is not null && (payload.StartsWith("{\"type\":\"" + StoredToolMediaType + "\",", StringComparison.Ordinal)
            || payload.StartsWith("{\"type\":\"" + AgentToolMedia.StructuredResultType + "\",", StringComparison.Ordinal)))
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                if (document.RootElement.TryGetProperty("structuredContent", out var structured))
                {
                    if (structured.ValueKind == JsonValueKind.Null) return caption;
                    var json = structured.GetRawText();
                    return string.IsNullOrEmpty(caption) || caption == json ? json : $"{caption}\n\nStructured result:\n{json}";
                }
            }
            catch (JsonException) { /* Render ordinary malformed tool output as text. */ }
        }
        return string.IsNullOrWhiteSpace(caption) ? ToolPayloadFallback(payload) : caption;
    }

    // A missing caption must never turn a storage locator into model text,
    // including when a historical record has been reformatted.
    internal static string? ToolPayloadFallback(string? payload)
    {
        if (payload is null || IsHostMedia(payload)) return null;
        if (!payload.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) return payload;
        // Recognition must not depend on the attachment still being valid or
        // small enough to hydrate. An unavailable file still has a private path.
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() is StoredToolImageType or StoredToolMediaType or BrowserFrameType) return null;
        }
        catch (JsonException) { /* Preserve ordinary non-JSON tool text. */ }
        return payload;
    }
}
