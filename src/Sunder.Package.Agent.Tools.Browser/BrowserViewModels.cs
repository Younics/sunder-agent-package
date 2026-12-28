using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Tools.Browser;

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserViewTarget(Guid SessionId, Guid TabId, long Revision);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserViewTab(BrowserViewTarget Target, string Address, bool IsPreview, string? Title);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserTabActivity(BrowserViewTab Tab, Guid? StoppableAction);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserTabSnapshot(bool Connected, IReadOnlyList<BrowserTabActivity> Tabs);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
public sealed record BrowserRequest(Guid RequestId, BrowserViewTarget Target, string Action, bool UserLink,
    string? Url = null, string? Selector = null, string? Text = null,
    [property: SunderValueConstraints(Minimum = "200", Maximum = "2048")] int? Width = null,
    [property: SunderValueConstraints(Minimum = "200", Maximum = "2048")] int? Height = null);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record BrowserLocalContent(string Entry, IReadOnlyDictionary<string, string> Files);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed record BrowserReply(Guid RequestId, BrowserViewTab Tab, string? Summary, string? Content,
    string? Attachment = null, bool Revoked = false);

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal static class BrowserContent
{
    private const int MaxBytes = 8 * 1024 * 1024;

    internal static bool IsPageKey(string? key) => key is "ArrowUp" or "ArrowDown" or "ArrowLeft" or "ArrowRight"
        or "Enter" or "Escape" or "Space" or [>= 'a' and <= 'z' or >= '0' and <= '9'];

    internal static SunderContent Encode<T>(T data)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Browser content is too large.");
        return SunderContent.FromBytes(bytes, "application/json", "browser.json");
    }

    internal static async Task<T> ReadAsync<T>(SunderContent content, CancellationToken token)
    {
        if (content.MediaType != "application/json" || content.Length is not (> 0 and <= MaxBytes))
            throw new InvalidDataException("Invalid Browser content.");
        await using var stream = await content.OpenReadAsync(token);
        var bytes = new byte[(int)content.Length.Value];
        await stream.ReadExactlyAsync(bytes, token);
        if (await stream.ReadAsync(new byte[1], token) != 0 || content.Sha256 != Convert.ToHexStringLower(SHA256.HashData(bytes)))
            throw new InvalidDataException("Incomplete Browser content.");
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Missing Browser content.");
    }

    internal static bool IsWebsite(string? url) => url is { Length: > 0 and <= 8192 }
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        && uri.UserInfo.Length == 0 && uri.Host.Length != 0;

    internal static string PublicAddress(string url) =>
        IsWebsite(url) ? new Uri(url).GetLeftPart(UriPartial.Path) : "about:blank";
}
