using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sunder.Package.Agent.Builder;

#if !SUNDER_BROWSER
[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
#endif
internal static class BuilderProjectDriverOutputs
{
    internal const string SupportedFramework = "net11.0";

    internal const string NodeDevelopmentScript = "sunder:dev:once";
    private const int MaximumMetadata = 1024 * 1024;
    private const string Manifest = "manifest/sunder-package.json";
    private const string Index = "manifest/content-index.json";
    private const string BrowserRid = "browser-wasm";
    private const string BrowserRoot = "payload/app/" + BrowserRid + "/";

    internal static string DevelopmentFolder(BuilderProjectInspection project, string configuration)
    {
        var root = project.Kind == BuilderProjectKind.Dotnet ? Path.Combine(project.ProjectFolder, "bin", configuration, DotnetFramework(project)) : NodeOutput(project);
        var path = Path.Combine(root, "sunder-dev");
        BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, path);
        return path;
    }

    internal static string ArchivePath(BuilderProjectInspection project)
    {
        if (project.Kind == BuilderProjectKind.Dotnet) return Path.Combine(project.ProjectFolder, "bin", "Release", DotnetFramework(project), project.PackageId + ".sunderpkg");
        using var config = ReadJson(project.EntryPoint);
        var version = config.RootElement.GetProperty("version").GetString() ?? "";
        if (!Regex.IsMatch(version, @"^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) || version.Length > 128)
            throw new InvalidDataException("The package version is not a canonical archive version.");
        var path = Path.Combine(NodeOutput(project), project.PackageId + "." + version + ".sunderpkg");
        BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, path);
        return path;
    }

    internal static void RequireScript(string root, string script)
    {
        using var json = ReadJson(Path.Combine(root, "package.json"));
        if (!json.RootElement.TryGetProperty("scripts", out var scripts) || !scripts.TryGetProperty(script, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidOperationException($"The project has no '{script}' script. Update its coordinated Sunder tooling/scripts before retrying.");
    }

    internal static async Task<string> ValidateDevelopmentAsync(string path, BuilderProjectInspection project, string rid, bool requireApp, CancellationToken token)
    {
        BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, path);
        var manifestPath = Contained(path, Manifest);
        var manifestBytes = ReadMetadata(manifestPath);
        using var manifest = BuilderProjectFiles.Json(manifestBytes);
        var targets = ValidateManifest(manifest.RootElement, project, rid, requireApp);
        var indexPath = Contained(path, Index);
        var indexBytes = ReadMetadata(indexPath);
        using var index = BuilderProjectFiles.Json(indexBytes);
        var entries = ValidateIndex(index.RootElement);
        if (!entries.ContainsKey(Manifest)) throw new InvalidDataException("The development output index omits its manifest.");
        ValidateEntryPoints(targets, entries);
        long total = 0;
        foreach (var (name, evidence) in entries)
        {
            token.ThrowIfCancellationRequested();
            var file = Contained(path, name);
            var info = new FileInfo(file);
            if (!info.Exists || info.Length != evidence.Size || (total += evidence.Size) > 1024L * 1024 * 1024)
                throw new InvalidDataException("Development output has a missing, oversized or changed indexed file.");
            await using var stream = File.OpenRead(file);
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
            if (!string.Equals(digest, evidence.Hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Development output failed its content-index checksum check. Rebuild the project.");
        }
        if (!manifestBytes.AsSpan().SequenceEqual(ReadMetadata(manifestPath)) || !indexBytes.AsSpan().SequenceEqual(ReadMetadata(indexPath)))
            throw new InvalidDataException("Development metadata changed during output validation.");
        // Canonical V1 full-source identity: SHA256(manifest SHA256 || content-index SHA256).
        // The Host independently validates the entire selected output again before staging it.
        return Convert.ToHexStringLower(SHA256.HashData([.. SHA256.HashData(manifestBytes), .. SHA256.HashData(indexBytes)]));
    }

    internal static async Task ValidateArchiveAsync(string archivePath, BuilderProjectInspection project, string rid, CancellationToken token)
    {
        BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, archivePath);
        if (!File.Exists(archivePath) || new FileInfo(archivePath).Length > 1024L * 1024 * 1024) throw new InvalidDataException("The package command did not produce a bounded canonical archive.");
        await using var file = File.OpenRead(archivePath);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        if (archive.Entries.Count > 4096) throw new InvalidDataException("The package archive has too many entries.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            _ = Contained(project.ProjectFolder, entry.FullName);
            if (!names.Add(entry.FullName)) throw new InvalidDataException("The package archive has duplicate or case-colliding entries.");
        }
        var manifestBytes = await ReadEntryAsync(archive.GetEntry(Manifest), token).ConfigureAwait(false);
        using var manifest = BuilderProjectFiles.Json(manifestBytes);
        var targets = ValidateManifest(manifest.RootElement, project, rid, requireApp: false);
        using var index = BuilderProjectFiles.Json(await ReadEntryAsync(archive.GetEntry(Index), token).ConfigureAwait(false));
        var evidence = ValidateIndex(index.RootElement);
        ValidateEntryPoints(targets, evidence);
        if (!evidence.TryGetValue(Manifest, out var manifestEvidence) || manifestEvidence.Size != manifestBytes.Length ||
            !string.Equals(manifestEvidence.Hash, Convert.ToHexStringLower(SHA256.HashData(manifestBytes)), StringComparison.OrdinalIgnoreCase) ||
            evidence.ContainsKey(Index) || archive.Entries.Count != evidence.Count + 1 ||
            evidence.Any(file => archive.GetEntry(file.Key)?.Length != file.Value.Size))
            throw new InvalidDataException("The package archive differs from its indexed manifest or payload.");
    }

    private sealed record OutputTarget(string Role, string Rid, string EntryPoint);

    private static OutputTarget[] ValidateManifest(JsonElement manifest, BuilderProjectInspection project, string rid, bool requireApp)
    {
        var version = manifest.GetProperty("manifestVersion").GetInt32();
        if (manifest.GetProperty("archiveFormatVersion").GetInt32() != 1 || version is not (1 or 2) ||
            manifest.GetProperty("id").GetString() != project.PackageId || string.IsNullOrEmpty(manifest.GetProperty("version").GetString()))
            throw new InvalidDataException("Output manifest does not describe the selected canonical Sunder package.");
        var targets = manifest.GetProperty("targets");
        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() < 1 || targets.GetArrayLength() > (version == 2 ? 13 : 12))
            throw new InvalidDataException("Output manifest contains an invalid number of targets.");
        if (project.Kind == BuilderProjectKind.Dotnet && project.TargetFramework is not (null or SupportedFramework))
            throw new InvalidDataException($"Package Maker requires a single {SupportedFramework} target.");
        var workerFramework = project.Kind == BuilderProjectKind.Dotnet ? SupportedFramework : "node24";
        var result = new OutputTarget[targets.GetArrayLength()];
        var keys = new HashSet<(string, string)>();
        var index = 0;
        foreach (var item in targets.EnumerateArray())
        {
            var target = new OutputTarget(item.GetProperty("role").GetString() ?? "",
                item.GetProperty("rid").GetString() ?? "", item.GetProperty("entryPoint").GetString() ?? "");
            if (target.Role is not ("app" or "runtime") || target.Rid.Length is < 1 or > 40 ||
                target.Rid.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-') || !keys.Add((target.Role, target.Rid)))
                throw new InvalidDataException("Output manifest contains an invalid or duplicate target key.");
            if (target.Rid == BrowserRid)
            {
                if (version != 2 || target.Role != "app" || item.GetProperty("kind").GetString() != "browser" ||
                    !item.TryGetProperty("sdkVersion", out var sdk) || sdk.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sdk.GetString()) ||
                    target.EntryPoint != "index.html" || item.TryGetProperty("targetFramework", out _) ||
                    item.TryGetProperty("avaloniaVersion", out _) || item.TryGetProperty("executionRuntime", out _) ||
                    !item.TryGetProperty("views", out var views) || views.ValueKind != JsonValueKind.Array || views.GetArrayLength() is < 1 or > 32 ||
                    !item.TryGetProperty("requiredHostCapabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Array ||
                    !capabilities.EnumerateArray().Any(capability => capability.ValueKind == JsonValueKind.String && capability.GetString() == "browser-bridge.v1"))
                    throw new InvalidDataException("Output manifest contains an invalid Browser presentation.");
                result[index++] = target;
                continue;
            }
            if (item.TryGetProperty("browserAccess", out _))
                throw new InvalidDataException("Output manifest contains an invalid native target.");
            // Shell-built output can be applied without evaluating the project.
            var framework = (target.Role, item.GetProperty("kind").GetString()) switch
            {
                ("runtime", "worker") => workerFramework,
                ("app", "avalonia") => SupportedFramework,
                ("app", "web") => null,
                _ => throw new InvalidDataException("Output manifest contains an unsupported target kind."),
            };
            if (framework is not null && (!item.TryGetProperty("targetFramework", out var actual)
                || actual.ValueKind != JsonValueKind.String || actual.GetString() != framework))
                throw new InvalidDataException($"Rebuild the {target.Role} target for {target.Rid} with {framework} before applying this output.");
            ValidateRelativePath(target.EntryPoint);
            result[index++] = target;
        }
        if (version == 2 && (!keys.Contains(("app", BrowserRid)) || !result.Any(t => t.Role == "app" && t.Rid != BrowserRid)))
            throw new InvalidDataException("A version 2 manifest requires both native and Browser App targets.");
        if (!keys.Contains(("runtime", rid)) || requireApp && !keys.Contains(("app", rid)))
            throw new InvalidDataException($"Output manifest has no complete current-RID ({rid}) development target.");
        if (version == 2 && result.Any(t => t.Rid is not (BrowserRid or "win-x64" or "win-arm64" or "linux-x64" or "linux-arm64" or "osx-x64" or "osx-arm64")))
            throw new InvalidDataException("Output manifest contains an invalid platform.");
        return result;
    }

    private static void ValidateEntryPoints(OutputTarget[] targets, IReadOnlyDictionary<string, (long Size, string Hash)> indexed)
    {
        var browserFiles = indexed.Where(file => file.Key.StartsWith(BrowserRoot, StringComparison.Ordinal)).ToArray();
        if (targets.Any(t => t.Rid == BrowserRid) != (browserFiles.Length != 0) || browserFiles.Length > 512 ||
            browserFiles.Any(file => file.Value.Size > 32L * 1024 * 1024) || browserFiles.Sum(file => file.Value.Size) > 64L * 1024 * 1024)
            throw new InvalidDataException("The indexed Browser payload is missing, unexpected or oversized.");
        foreach (var target in targets)
        {
            // Only native targets see shared layers. The Host validates the complete
            // presentation and its access declarations before admission.
            if (target.Rid == BrowserRid)
            {
                var path = BrowserRoot + target.EntryPoint;
                if (!indexed.TryGetValue(path, out var entry) || entry.Size == 0)
                    throw new InvalidDataException("The Browser payload requires its own nonempty index.html.");
                continue;
            }
            string[] candidates = [$"payload/shared/{target.EntryPoint}", $"payload/{target.Role}/shared/{target.EntryPoint}",
                $"payload/{target.Role}/{target.Rid}/{target.EntryPoint}"];
            var matches = candidates.Count(indexed.ContainsKey);
            if (matches != 1)
                throw new InvalidDataException(matches == 0
                    ? $"Output entry point '{target.EntryPoint}' does not resolve in target '{target.Role}/{target.Rid}' payload layers."
                    : $"Output entry point '{target.EntryPoint}' is ambiguous across target '{target.Role}/{target.Rid}' payload layers.");
        }
    }

    private static Dictionary<string, (long Size, string Hash)> ValidateIndex(JsonElement index)
    {
        if (index.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException("Unsupported output content index.");
        var result = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in index.GetProperty("files").EnumerateArray())
        {
            var name = entry.GetProperty("path").GetString() ?? "";
            var size = entry.GetProperty("size").GetInt64();
            var hash = entry.GetProperty("sha256").GetString() ?? "";
            if (result.Count >= 4096 || !names.Add(name) || size is < 0 or > 256L * 1024 * 1024 || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException("The output content index is malformed or exceeds its limits.");
            result.Add(name, (size, hash));
        }
        return result;
    }

    private static string NodeOutput(BuilderProjectInspection project)
    {
        using var json = ReadJson(project.EntryPoint);
        var directory = json.RootElement.TryGetProperty("outputDirectory", out var output) ? output.GetString() ?? "" : "dist";
        return Contained(project.ProjectFolder, directory);
    }

    private static string DotnetFramework(BuilderProjectInspection project)
    {
        var framework = project.TargetFramework;
        if (framework is null)
        {
            var xml = System.Xml.Linq.XDocument.Load(project.EntryPoint);
            var frameworks = xml.Descendants("TargetFramework").Select(element => element.Value.Trim()).Distinct().ToArray();
            if (frameworks is [var declared]) framework = declared;
        }
        return framework == SupportedFramework ? framework
            : throw new InvalidDataException($"Package Maker requires a single {SupportedFramework} target.");
    }

    internal static IReadOnlyList<string> BuiltOutputs(BuilderProjectInspection project)
    {
        if (project.Kind == BuilderProjectKind.Node) return [DevelopmentFolder(project, "Debug")];
        var outputs = new List<string>();
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            var root = Path.Combine(project.ProjectFolder, "bin", configuration);
            BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, root);
            if (!Directory.Exists(root)) continue;
            var directory = Path.Combine(root, SupportedFramework);
            BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, directory);
            if (Directory.Exists(directory)) outputs.Add(Path.Combine(directory, "sunder-dev"));
        }
        return outputs;
    }

    private static string Contained(string root, string relative)
    {
        ValidateRelativePath(relative);
        var path = Path.GetFullPath(Path.Combine(root, relative));
        BuilderProjectFiles.EnsureSafePath(root, path);
        return path;
    }

    private static void ValidateRelativePath(string relative)
    {
        if (relative.Length is < 1 or > 1024 || relative.Contains('\\') || relative.Contains(':') || relative.Any(char.IsControl) ||
            Path.IsPathRooted(relative) || relative.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("An output path is not a canonical contained file path.");
    }

    private static JsonDocument ReadJson(string path)
        => BuilderProjectFiles.Json(ReadMetadata(path));

    private static byte[] ReadMetadata(string path)
    {
        BuilderProjectFiles.EnsureSafePath(Path.GetDirectoryName(path)!, path);
        if (!File.Exists(path) || new FileInfo(path).Length > MaximumMetadata) throw new InvalidDataException("Required source/output metadata is missing or exceeds 1 MiB: " + path);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > MaximumMetadata) throw new InvalidDataException("Required source/output metadata grew beyond its byte limit.");
        return bytes;
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry? entry, CancellationToken token)
    {
        if (entry is null || entry.Length is < 1 or > MaximumMetadata) throw new InvalidDataException("Archive metadata is missing or oversized.");
        await using var stream = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0) throw new InvalidDataException("Archive metadata exceeds its declared length.");
        return bytes;
    }
}
