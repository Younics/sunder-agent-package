namespace Sunder.Agent.Execution.Common;

internal sealed record StaticWorkspaceAsset(string ContentType, FileStream Content)
{
    internal static LocalSecureRoot OpenDirectory(LocalSecureRoot workspace, string path, CancellationToken token)
    {
        if (HostSecurePathEngine.GetRelativeSegments(workspace.Path, path).Any(part => part.StartsWith('.')))
            throw new InvalidOperationException("Choose a public workspace directory to serve.");
        using var session = LocalSecurePathSession.CreateBorrowed(workspace, path, createParents: false, hooks: null, token);
        using var directory = session.OpenTarget();
        if (directory.Handle.Kind != LocalSecureNodeKind.Directory)
            throw new InvalidOperationException("The static server requires a workspace directory.");
        return new(workspace.Platform, [directory.Handle.RetainForTraversal()], path, workspace.Volume);
    }

    internal static StaticWorkspaceAsset? Open(LocalSecureRoot root, string? url, CancellationToken token)
    {
        if (url is not { Length: > 0 and <= 4096 } || url[0] != '/') return null;
        var query = url.IndexOf('?');
        var path = Uri.UnescapeDataString(url[1..(query < 0 ? url.Length : query)]);
        if (path.Length == 0 || path.EndsWith('/')) path += "index.html";
        if (path.IndexOfAny(['\\', ':', '%', '?', '#']) >= 0 || path.Any(char.IsControl)
            || path.Split('/').Any(part => part.Length == 0 || part.StartsWith('.') || part.EndsWith(' ') || part.EndsWith('.')))
            return null;

        var type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html",
            ".css" => "text/css",
            ".js" or ".mjs" => "text/javascript",
            ".json" => "application/json",
            ".wasm" => "application/wasm",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".svg" => "image/svg+xml",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            _ => null,
        };
        if (type is null) return null;

        try
        {
            using var session = LocalSecurePathSession.CreateBorrowed(root, Path.Combine(root.Path, path),
                createParents: false, hooks: null, token);
            using var target = session.OpenTarget();
            if (target.Handle.Kind != LocalSecureNodeKind.RegularFile || target.Handle.LinkCount != 1) return null;
            return new(type, HostFileSystemExecutor.OpenReadStream(target.Handle));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
