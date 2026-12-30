namespace Sunder.Agent.Execution.Common;

// Resolve names for classification only. Each caller chooses how to identify
// the existing prefix and applies its own containment and access policy.
internal static class HostLinkResolution
{
    private const int MaximumSymbolicLinkDepth = 40;

    internal static string Resolve(string path, Func<string, string> existingPath)
    {
        var fullPath = Path.GetFullPath(path);
        var linksFollowed = 0;

        while (true)
        {
            var root = Path.GetPathRoot(fullPath)
                ?? throw new InvalidOperationException($"Path '{path}' has no filesystem root.");
            var pendingSegments = new Queue<string>(fullPath[root.Length..]
                .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));
            var current = root;
            var redirected = false;

            while (pendingSegments.TryDequeue(out var segment))
            {
                current = Path.Combine(current, segment);
                if (TryResolveSymbolicLink(current, out var linkTarget))
                {
                    if (++linksFollowed > MaximumSymbolicLinkDepth)
                    {
                        throw new IOException($"Too many symbolic links were encountered while resolving '{path}'.");
                    }

                    fullPath = pendingSegments.Count == 0
                        ? linkTarget
                        : Path.Combine([linkTarget, .. pendingSegments]);
                    fullPath = Path.GetFullPath(fullPath);
                    redirected = true;
                    break;
                }

                if (!Directory.Exists(current) && !File.Exists(current))
                {
                    var parent = existingPath(Path.GetDirectoryName(current)!);
                    return Path.GetFullPath(Path.Combine([parent, segment, .. pendingSegments]));
                }
            }

            if (!redirected)
            {
                return existingPath(current);
            }
        }
    }

    private static bool TryResolveSymbolicLink(string path, out string targetPath)
    {
        FileSystemInfo[] candidates = Directory.Exists(path)
            ? [new DirectoryInfo(path)]
            : File.Exists(path)
                ? [new FileInfo(path)]
                : [new FileInfo(path), new DirectoryInfo(path)];

        foreach (var candidate in candidates)
        {
            string? reportedTarget;
            try
            {
                reportedTarget = candidate.LinkTarget;
            }
            catch (IOException)
            {
                continue;
            }

            if (reportedTarget is null)
            {
                continue;
            }

            targetPath = Path.GetFullPath(
                Path.IsPathRooted(reportedTarget)
                    ? reportedTarget
                    : Path.Combine(Path.GetDirectoryName(path)!, reportedTarget));
            return true;
        }

        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException($"Reparse point '{path}' could not be resolved.");
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }

        targetPath = string.Empty;
        return false;
    }
}
