using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

/// <summary>Only the exact requested Sunder archives are eligible in a flat developer feed.</summary>
internal static class BuilderLocalPackageFeed
{
    internal static readonly string[] NpmIds = ["@younics/sunder-sdk", "@younics/sunder-package-tool", "@younics/create-sunder-package"];
    internal static readonly string[] NuGetIds = ["Sunder.Package.Build", "Sunder.Package.Templates", "Sunder.Sdk", "Sunder.Sdk.Avalonia", "Sunder.Sdk.Stacks", "Sunder.Sdk.Worker"];
    internal sealed record Archive(string Id, string Version, string Name, string Path);

    internal static Archive[] Select(string source, IReadOnlyDictionary<string, string> versions, bool npm)
    {
        var files = Directory.EnumerateFileSystemEntries(source).Take(4097).ToArray();
        if (files.Length > 4096) throw new InvalidDataException("Local package feed exceeds 4,096 top-level entries.");
        return versions.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var (id, version) = pair;
            if (!(npm ? NpmIds : NuGetIds).Contains(id, StringComparer.Ordinal) || !SemanticVersion.TryParse(version, out _))
                throw new InvalidDataException($"Unsupported local package {id}@{version}.");
            var prefix = npm ? id.TrimStart('@').Replace('/', '-') + "-" : id + ".";
            var name = prefix + version + (npm ? ".tgz" : ".nupkg");
            var matches = files.Where(path => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) throw new InvalidDataException($"Expected {id}@{version} in {source} as {name} (found {matches.Length}).");
            return new Archive(id, version, Path.GetFileName(matches[0]), matches[0]);
        }).ToArray();
    }
}
