using System.Security.Cryptography;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Skills.Runtime;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class SkillFileContent
{
    internal const string Zip = "application/zip";
    private const string Markdown = "text/markdown";

    private static int Limit(string mediaType) => mediaType switch
    {
        Zip => SkillTransferLimits.MaxPickedZipBytes,
        Markdown => SkillTransferLimits.MaxSkillMarkdownBytes,
        _ => 0,
    };

    internal static async Task<SunderContent> CreateAsync(string name, Stream source, CancellationToken token)
    {
        var zip = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (!zip && !string.Equals(name, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose SKILL.md or a ZIP file.");
        var type = zip ? Zip : Markdown;
        var limit = Limit(type);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var size = Math.Min(buffer.Length, limit + 1 - (int)output.Length);
            var count = await source.ReadAsync(buffer.AsMemory(0, size), token).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > limit)
                throw new InvalidDataException(zip ? "Choose a ZIP file up to 8 MiB." : "SKILL.md must be at most 1 MiB.");
            output.Write(buffer, 0, count);
        }
        token.ThrowIfCancellationRequested();
        if (output.Length == 0) throw new InvalidDataException("The selected file is empty.");
        return SunderContent.FromBytes(output.GetBuffer().AsMemory(0, (int)output.Length), type, zip ? "skills.zip" : "SKILL.md");
    }

    internal static async Task<byte[]> ReadAsync(SunderContent file, CancellationToken token)
    {
        if (file.Length is not { } length || length < 1 || length > Limit(file.MediaType) || file.Sha256 is not { Length: 64 } digest)
            throw new InvalidDataException("Invalid skill file metadata.");
        await using var source = await file.OpenReadAsync(token).ConfigureAwait(false);
        var bytes = new byte[(int)length];
        await source.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (await source.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0
            || Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
            throw new InvalidDataException("The skill file does not match its content reference.");
        return bytes;
    }
}
