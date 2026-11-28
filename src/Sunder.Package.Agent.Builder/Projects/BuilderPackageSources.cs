using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

/// <summary>The native package manager handles normal restores. Only a missing exact Sunder pin can select a local archive.</summary>
internal sealed class BuilderPackageSources(BuilderProjectDriverOptions defaults, Func<string, string, CancellationToken, Task<bool>>? unpublished = null)
{
    private static readonly HttpClient Registry = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(5) };
    private readonly Func<string, string, CancellationToken, Task<bool>> isUnpublished = unpublished ?? IsUnpublishedAsync;

    internal async Task<BuilderProjectDriverOptions> SelectAsync(BuilderProjectKind kind, string? entry, IBuilderJobReporter reporter, CancellationToken token)
    {
        var node = kind == BuilderProjectKind.Node;
        if (!File.Exists(Path.Combine(defaults.CacheRootPath, node ? BuilderLocalNpm.ConfigurationName : BuilderLocalNuGet.ConfigurationName)))
            return defaults;

        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        if (entry is null)
        {
            if (node)
            {
                pins.Add("@younics/create-sunder-package", defaults.NodeCreatorVersion);
                pins.Add("@younics/sunder-sdk", defaults.NodeSdkVersion);
            }
            else pins.Add("Sunder.Package.Templates", defaults.DotnetTemplateVersion);
        }
        else if (node) ReadNpmPins(Path.GetDirectoryName(entry)!, pins);
        else ReadNuGetPins(entry, pins);

        var missing = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, version) in pins)
            if (await isUnpublished(id, version, token).ConfigureAwait(false)) missing.Add(id, version);
        if (missing.Count == 0) return defaults;

        try
        {
            var options = node
                ? await BuilderLocalNpm.LoadOptionsAsync(defaults, missing, token).ConfigureAwait(false)
                : await BuilderLocalNuGet.LoadOptionsAsync(defaults, missing, token, isUnpublished: isUnpublished).ConfigureAwait(false);
            foreach (var (id, version) in missing) reporter.Report($"Using local {id}@{version}\n");
            return options;
        }
        catch (InvalidDataException error)
        {
            var packages = string.Join(", ", missing.Select(pair => $"{pair.Key}@{pair.Value}"));
            throw new InvalidDataException($"{packages} not found on {(node ? "public npm" : "NuGet.org")}. {error.Message}", error);
        }
    }

    // A timeout, credentials error, or server error is not evidence of a missing version.
    // Leave those cases with normal restore, which can still use its cache and project settings.
    private static async Task<bool> IsUnpublishedAsync(string id, string version, CancellationToken token)
    {
        // npm and NuGet normalize away build metadata when resolving registry versions.
        if (version.Contains('+')) return false;
        var lower = id.ToLowerInvariant();
        var url = id.StartsWith('@') ? $"https://registry.npmjs.org/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version)}"
            : $"https://api.nuget.org/v3-flatcontainer/{lower}/{version.ToLowerInvariant()}/{lower}.nuspec";
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        try
        {
            using var response = await Registry.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.NotFound;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    internal static bool HasNpmLock(string folder) => File.Exists(Path.Combine(folder, "npm-shrinkwrap.json")) || File.Exists(Path.Combine(folder, "package-lock.json"));

    private static void ReadNpmPins(string folder, Dictionary<string, string> pins)
    {
        if (HasNpmLock(folder)) return;
        using var document = BuilderProjectSource.Json(ReadFile(Path.Combine(folder, "package.json")));
        var requests = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var section in new[] { "dependencies", "devDependencies", "optionalDependencies" })
        {
            if (!document.RootElement.TryGetProperty(section, out var dependencies) || dependencies.ValueKind != JsonValueKind.Object) continue;
            foreach (var id in BuilderLocalPackageFeed.NpmIds)
            {
                if (!dependencies.TryGetProperty(id, out var spec)) continue;
                var value = spec.ValueKind == JsonValueKind.String ? spec.GetString() : null;
                // Leave precedence between different declarations (including file: overrides) to npm.
                requests[id] = requests.TryGetValue(id, out var previous) && previous != value ? null : value;
            }
        }
        foreach (var (id, value) in requests)
            if (value is not null && SemanticVersion.TryParse(value, out _)) pins.Add(id, value);
    }

    private static void ReadNuGetPins(string entry, Dictionary<string, string> pins)
    {
        var project = BuilderDotnetMetadata.ReadXml(BuilderProjectSource.Utf8.GetString(ReadFile(entry)).TrimStart('\uFEFF'));
        foreach (var coordinate in ((string?)project.Root?.Attribute("Sdk") ?? "").Split(';', StringSplitOptions.TrimEntries))
        {
            var parts = coordinate.Split('/');
            if (parts is ["Sunder.Package.Build", var version] && SemanticVersion.TryParse(version, out _))
                pins["Sunder.Package.Build"] = version;
        }
        ReadReferences(project);
        foreach (var import in project.Descendants("Import"))
        {
            var relative = ((string?)import.Attribute("Project"))?.Replace('\\', '/');
            if (relative is not ("Views/Avalonia.PackageReferences.props" or "Stacks/Stacks.PackageReferences.props")) continue;
            var path = Path.Combine(Path.GetDirectoryName(entry)!, relative);
            if (File.Exists(path)) ReadReferences(BuilderDotnetMetadata.ReadXml(BuilderProjectSource.Utf8.GetString(ReadFile(path)).TrimStart('\uFEFF')));
        }

        void ReadReferences(XDocument document)
        {
            foreach (var reference in document.Descendants("PackageReference"))
            {
                var id = Array.Find(BuilderLocalPackageFeed.NuGetIds, id => string.Equals(id, (string?)reference.Attribute("Include"), StringComparison.OrdinalIgnoreCase));
                // A bare NuGet version is a minimum. Only [version] is an exact project dependency.
                var spec = (string?)reference.Attribute("VersionOverride") ?? (string?)reference.Element("VersionOverride")
                    ?? (string?)reference.Attribute("Version") ?? (string?)reference.Element("Version");
                if (id is not null && BuilderLocalNuGet.ExactPin(spec) is { } version) pins[id] = version;
            }
        }
    }

    private static byte[] ReadFile(string path)
    {
        BuilderProjectSource.EnsureSafePath(path, path);
        using var file = File.OpenRead(path);
        if (file.Length > 16 * 1024 * 1024) throw new InvalidDataException($"Project file exceeds the 16 MiB inspection limit: {path}");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }
}
