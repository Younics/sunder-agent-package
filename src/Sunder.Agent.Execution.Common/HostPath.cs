namespace Sunder.Agent.Execution.Common;

public static class HostPath
{
    public static string ResolvePhysical(string path)
        => HostLinkResolution.Resolve(path, Path.GetFullPath);

    public static bool IsSameOrChild(string candidatePath, string rootPath, bool caseInsensitive)
    {
        var candidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(candidate, root, comparison)
               || candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }
}
