using System.Security.Cryptography;
using System.Text.Json;

namespace Sunder.Package.Agent.Protocol;

internal static class AgentToolMedia
{
    internal const string EnvelopeType = "sunder.tool-media.v1";
    internal const string StructuredResultType = "sunder.tool-structured-result.v1";
    internal const int MaximumBytes = 2 * 1024 * 1024;
    internal const int MaximumBase64Length = (MaximumBytes + 2) / 3 * 4;

    internal static string? FileName(string? mediaType) => mediaType switch
    {
        "image/png" => "tool-output.png",
        "image/jpeg" => "tool-output.jpg",
        "image/gif" => "tool-output.gif",
        "image/webp" => "tool-output.webp",
        "application/pdf" => "tool-output.pdf",
        _ => null,
    };

    internal static string? DetectType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("%PDF-"u8)) return "application/pdf";
        if (bytes is [137, 80, 78, 71, 13, 10, 26, 10, ..]) return "image/png";
        if (bytes is [0xff, 0xd8, 0xff, ..]) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return "image/webp";
        return null;
    }

    internal static string Encode(string mediaType, ReadOnlyMemory<byte> bytes, JsonElement? structuredContent = null)
    {
        if (bytes.Length is 0 or > MaximumBytes || DetectType(bytes.Span) != mediaType)
            throw new InvalidDataException("Tool media must contain a complete supported file of at most 2 MiB.");
        return JsonSerializer.Serialize(new
        {
            type = EnvelopeType, mediaType, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes.Span)),
            bytes, structuredContent,
        });
    }
}
