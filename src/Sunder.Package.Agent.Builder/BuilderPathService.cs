using Sunder.Agent.Execution.Common;
using Sunder.Package.Format;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

public sealed class BuilderPathService
{
    public string ResolveContainedHostPath(string hostPath, string allowedRoot)
    {
        var physicalPath = ResolvePhysicalPath(hostPath);
        var physicalRoot = ResolvePhysicalPath(allowedRoot);
        if (!IsSameOrChildPath(physicalPath, physicalRoot))
        {
            throw new InvalidOperationException($"Host path '{hostPath}' resolves outside the selected parent folder.");
        }

        return physicalPath;
    }

    public string ResolveCreationFolder(string parentFolder, string subfolder)
    {
        if (!Path.IsPathFullyQualified(parentFolder)) throw new ArgumentException("Choose an absolute local parent folder.");
        if (string.IsNullOrWhiteSpace(subfolder) || subfolder is "." or ".."
            || subfolder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || subfolder.Contains('/') || subfolder.Contains('\\'))
            throw new ArgumentException("Enter a single subfolder name, without path separators.");
        return ResolveContainedHostPath(Path.Combine(parentFolder, subfolder), parentFolder);
    }

    public string CanonicalEntryPoint(string path) => ResolvePhysicalPath(path);

    public bool SameEntryPoint(string left, string right)
        => string.Equals(CanonicalEntryPoint(left), CanonicalEntryPoint(right), StringComparison.Ordinal);

    public string FormatLocalPath(string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
        {
            return string.Empty;
        }

        var fullPath = Path.GetFullPath(hostPath.Trim());
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var normalizedHome = Path.GetFullPath(home).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedHome, PathComparison)
                || fullPath.StartsWith(normalizedHome + Path.DirectorySeparatorChar, PathComparison)
                || fullPath.StartsWith(normalizedHome + Path.AltDirectorySeparatorChar, PathComparison))
            {
                var relative = fullPath[normalizedHome.Length..]
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Replace(Path.DirectorySeparatorChar, '/');
                return string.IsNullOrWhiteSpace(relative) ? "~" : $"~/{relative}";
            }
        }

        return fullPath.Replace(Path.DirectorySeparatorChar, '/');
    }

    public string ToProjectName(string displayName)
        => SunderPackageNames.ProjectName(displayName);

    public string ToPackageId(string displayName)
    {
        var parts = displayName
            .ToLowerInvariant()
            .Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => new string(part.Where(static character => character is >= 'a' and <= 'z' or >= '0' and <= '9').ToArray()))
            .Where(part => part.Length > 0)
            .ToArray();
        if (parts.Length == 0)
        {
            return "local.sunder.package";
        }

        var packageId = "local." + string.Join('.', parts);
        if (packageId.Length > PackageId.MaximumLength)
        {
            packageId = packageId[..PackageId.MaximumLength].TrimEnd('.');
        }

        return PackageId.TryParse(packageId, out _) ? packageId : "local.sunder.package";
    }

    public static bool IsContractsProjectFile(string path)
        => Path.GetFileNameWithoutExtension(path).EndsWith(".Contracts", StringComparison.OrdinalIgnoreCase);

    // Read the actual spelling before appending missing segments. Case folding
    // would authorize a different-case sibling in a case-sensitive directory.
    private static string ResolvePhysicalPath(string path)
        => HostLinkResolution.Resolve(path, BuilderPhysicalPath.ReadExisting);

    private static bool IsSameOrChildPath(string candidatePath, string rootPath)
    {
        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return string.Equals(candidate, root, StringComparison.Ordinal)
               || candidate.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
}
