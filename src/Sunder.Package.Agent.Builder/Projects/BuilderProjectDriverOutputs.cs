using System.Text.Json;
using Sunder.Package.Format;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

#if !SUNDER_BROWSER
[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
#endif
internal static class BuilderProjectDriverOutputs
{
    internal const string SupportedFramework = "net11.0";
    internal const string NodeDevelopmentScript = "sunder:dev:once";
    private const int MaximumMetadata = 1024 * 1024;

    internal static string DevelopmentFolder(BuilderProjectInspection project, string configuration)
    {
        var root = project.Kind == BuilderProjectKind.Dotnet ? Path.Combine(project.ProjectFolder, "bin", configuration, DotnetFramework(project)) : NodeOutput(project);
        var path = Path.Combine(root, "sunder-dev");
        BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, path);
        return path;
    }

    internal static string ArchivePath(BuilderProjectInspection project)
    {
        var path = project.Kind == BuilderProjectKind.Dotnet
            ? Path.Combine(project.ProjectFolder, "bin", "Release", DotnetFramework(project), project.PackageId + ".sunderpkg")
            : Path.Combine(NodeOutput(project), project.PackageId + "." + NodeVersion(project) + ".sunderpkg");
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
        var result = await SunderPackageArchiveInspector.InspectDevelopmentAsync(path, token).ConfigureAwait(false);
        RequireProject(result, project, rid, requireApp);
        return result.SourceContentIdentity!;
    }

    internal static async Task<string> ValidateArchiveAsync(string archivePath, BuilderProjectInspection project, string rid, CancellationToken token)
    {
        BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, archivePath);
        if (!File.Exists(archivePath)) throw new InvalidDataException("The package command did not produce a canonical archive.");
        var expectedVersion = project.Kind == BuilderProjectKind.Node ? NodeVersion(project) : null;
        var result = await SunderPackageArchiveInspector.InspectArchiveAsync(archivePath, token).ConfigureAwait(false);
        RequireProject(result, project, rid, requireApp: false);
        if (expectedVersion is not null && result.Manifest!.Version != expectedVersion)
            throw new InvalidDataException("Archive version does not match the selected Node project.");
        return result.ArchiveSha256!;
    }

    // Core owns the format, projection and byte checks. Maker owns which
    // project and toolchain the user chose. Never evaluate a project to apply it.
    private static void RequireProject(SunderPackageArchiveValidationResult result, BuilderProjectInspection project, string rid, bool requireApp)
    {
        if (!result.Success)
            throw new InvalidDataException("Package validation failed: " + string.Join(" ", result.Errors.Take(3)));
        if (result.Manifest!.Id != project.PackageId)
            throw new InvalidDataException("Output manifest does not describe the selected canonical Sunder package.");
        if (project.Kind == BuilderProjectKind.Dotnet && project.TargetFramework is not (null or SupportedFramework))
            throw new InvalidDataException($"Package Maker requires a single {SupportedFramework} target.");
        var dotnet = project.Kind == BuilderProjectKind.Dotnet;
        var targets = result.Manifest.Targets!.OfType<SunderPackageTargetManifest>();
        var workerFound = false;
        var appFound = false;
        foreach (var target in targets)
        {
            // The inspector validates the isolated Browser payload. Only native
            // targets can satisfy this machine's App and Worker requirements.
            if (target.Kind == SunderPackageFormat.BrowserTargetKind) continue;
            var worker = target.Role == SunderPackageFormat.RuntimeHostRole;
            if (target.Rid == rid)
            {
                if (worker) workerFound = true;
                else appFound = true;
            }
            var framework = worker && !dotnet ? "node24" : SupportedFramework;
            if (target.Kind != SunderPackageFormat.WebTargetKind && target.TargetFramework != framework)
                throw new InvalidDataException($"Rebuild the {target.Role} target for {target.Rid} with {framework} before applying this output.");
            if (worker && (target.ExecutionRuntime!.Id != (dotnet ? SunderPackageFormat.DotNetExecutionRuntimeId : SunderPackageFormat.NodeExecutionRuntimeId)
                || target.ExecutionRuntime.ModuleAbi != (dotnet ? SunderPackageFormat.DotNetWorkerModuleAbi : SunderPackageFormat.NodeWorkerModuleAbi)))
                throw new InvalidDataException("The Worker runtime does not match the selected project.");
        }
        if (!workerFound || requireApp && !appFound)
            throw new InvalidDataException($"Output manifest has no complete current-RID ({rid}) development target.");
    }

    private static string NodeVersion(BuilderProjectInspection project)
    {
        using var config = ReadJson(project.EntryPoint);
        var version = config.RootElement.GetProperty("version").GetString() ?? "";
        if (version.Length > 128 || !SemanticVersion.TryParse(version, out _))
            throw new InvalidDataException("The package version is not a canonical archive version.");
        return version;
    }

    private static string NodeOutput(BuilderProjectInspection project)
    {
        using var json = ReadJson(project.EntryPoint);
        var relative = json.RootElement.TryGetProperty("outputDirectory", out var output) ? output.GetString() ?? "" : "dist";
        if (relative.Length is < 1 or > 1024 || relative.Contains('\\') || relative.Contains(':') || relative.Any(char.IsControl) ||
            Path.IsPathRooted(relative) || relative.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("An output path is not a canonical contained file path.");
        var path = Path.GetFullPath(Path.Combine(project.ProjectFolder, relative));
        BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, path);
        return path;
    }

    private static string DotnetFramework(BuilderProjectInspection project)
    {
        var framework = project.TargetFramework;
        if (framework is null)
        {
            BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, project.EntryPoint);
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
            var directory = Path.Combine(project.ProjectFolder, "bin", configuration, SupportedFramework);
            BuilderProjectFiles.EnsureSafePath(project.ProjectFolder, directory);
            if (Directory.Exists(directory)) outputs.Add(Path.Combine(directory, "sunder-dev"));
        }
        return outputs;
    }

    private static JsonDocument ReadJson(string path)
    {
        BuilderProjectFiles.EnsureSafePath(Path.GetDirectoryName(path)!, path);
        using var input = File.OpenRead(path);
        var length = input.Length;
        if (length > MaximumMetadata) throw new InvalidDataException("Required source metadata exceeds 1 MiB: " + path);
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Source metadata changed while reading.");
        return BuilderProjectFiles.Json(bytes);
    }
}
