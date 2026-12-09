using System.Text.Json;
using ModelContextProtocol.Protocol;
using Sunder.Package.Agent.Protocol;

namespace Sunder.Package.Agent.Mcp;

public sealed partial class McpToolSource
{
    private sealed record SerializedMcpResult(string? Content, string? StructuredPayloadJson, bool WasTruncated);

    private static SerializedMcpResult SerializeResult(JsonElement? structuredContent, IList<ContentBlock>? content)
    {
        if (structuredContent is { ValueKind: JsonValueKind.Undefined }) structuredContent = null;
        var text = new List<string>();
        string? media = null;
        var omitted = false;
        foreach (var block in content ?? [])
        {
            switch (block)
            {
                case TextContentBlock item:
                    text.Add(item.Text);
                    break;
                case EmbeddedResourceBlock { Resource: TextResourceContents resource }:
                    text.Add(resource.Text);
                    break;
                case ResourceLinkBlock link:
                    text.Add(link.Uri.Length <= 2048 && !link.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                        ? $"Resource: {link.Name} ({link.Uri})" : $"Resource: {link.Name}");
                    break;
                case ImageContentBlock image:
                    AddMedia(image.MimeType, image.Data.Length, () => image.DecodedData);
                    break;
                case EmbeddedResourceBlock { Resource: BlobResourceContents blob }:
                    AddMedia(blob.MimeType, blob.Blob.Length, () => blob.DecodedData);
                    break;
                default:
                    text.Add($"[Unsupported MCP {block.Type} block omitted.]");
                    omitted = true;
                    break;
            }
        }

        var caption = text.Count == 0 ? null : string.Join("\n\n", text);
        string? structuredJson = null;
        if (structuredContent is { } structured)
        {
            // MCP servers own their JSON. A "type" property in that JSON must
            // never let the server impersonate the host's attachment envelope.
            structuredJson = caption is not null || structured.ValueKind == JsonValueKind.Object && structured.TryGetProperty("type", out _)
                ? JsonSerializer.Serialize(new { type = AgentToolMedia.StructuredResultType, structuredContent })
                : structured.GetRawText();
        }
        return new(caption, media ?? structuredJson, omitted);

        void AddMedia(string? mime, int encodedLength, Func<ReadOnlyMemory<byte>> decode)
        {
            if (media is not null || AgentToolMedia.FileName(mime) is null || encodedLength > AgentToolMedia.MaximumBase64Length)
            {
                text.Add("[MCP attachment omitted: one supported image or PDF of up to 2 MiB can be returned per call.]");
                omitted = true;
                return;
            }
            try
            {
                media = AgentToolMedia.Encode(mime!, decode(), structuredContent);
                text.Add($"[Attached {mime}]");
            }
            catch (Exception error) when (error is FormatException or InvalidDataException)
            {
                text.Add("[MCP attachment omitted: invalid media bytes.]");
                omitted = true;
            }
        }
    }
}
