using System.Xml.Linq;
using System.Reflection;
using System.Text.Json;

namespace Sunder.Package.Agent.Tests;

internal sealed record RuntimePackageProject(
    string Name,
    string ProjectPath,
    string MetadataPath,
    string? AppProjectPath,
    IReadOnlyList<string> ProtocolProjectPaths)
{
    public string DirectoryPath => Path.GetDirectoryName(ProjectPath)!;

    public string PackageDirectoryPath => Path.GetDirectoryName(MetadataPath)!;

    public string ProgramPath => Path.Combine(DirectoryPath, "obj",
        typeof(RuntimePackageProject).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration,
        "net11.0", "sunder-analysis", System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
        "sunder-rpc", "roles", "worker", "worker-entry.g.cs");

    public string FamilyId => AgentPackageRepositoryInventory.GetRuntimePackageId(Name);
    public string Version => GetProperty("Version") ?? throw new InvalidDataException("Canonical package needs its own Version.");

    public string? Role => GetProperty("SunderPackageRole");

    public string ManifestPath => Path.Combine(DirectoryPath, "bin",
        typeof(RuntimePackageProject).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration,
        "net11.0", "sunder-dev", "manifest", "sunder-package.json");

    public bool IsWorker => HasTarget("runtime", "worker");

    public bool HasAppRole => HasTarget("app", "avalonia");

    public string? AppAssemblyName => HasAppRole ? Name + ".App" : null;

    public IReadOnlyList<string> RoleProjectPaths =>
    [
        ProjectPath,
        .. AppProjectPath is null ? [] : new[] { AppProjectPath },
        .. ProtocolProjectPaths,
    ];

    private string? GetProperty(string name)
        => GetProjectProperty(ProjectPath, name);

    private bool HasTarget(string role, string kind)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(ManifestPath));
        return manifest.RootElement.GetProperty("targets").EnumerateArray().Any(target =>
            target.GetProperty("role").GetString() == role && target.GetProperty("kind").GetString() == kind);
    }

    private static string? GetProjectProperty(string projectPath, string name)
        => XDocument.Load(projectPath)
            .Descendants(name)
            .Select(static property => property.Value)
            .SingleOrDefault();
}

internal static class AgentPackageRepositoryInventory
{
    private static readonly Lazy<DirectoryInfo> RepositoryRootValue = new(FindRepositoryRoot);

    public static DirectoryInfo RepositoryRoot => RepositoryRootValue.Value;

    // Keep the reviewed native role/capability inventory independent of the
    // Browser presentation. Never drop an unknown or duplicate App target.
    public static JsonElement[] NativeTargets(JsonElement manifest)
    {
        var targets = manifest.GetProperty("targets").EnumerateArray().ToArray();
        var native = targets.Where(t => t.GetProperty("rid").GetString() != "browser-wasm").ToArray();
        var browser = targets.Where(t => t.GetProperty("rid").GetString() == "browser-wasm").ToArray();
        if (manifest.GetProperty("manifestVersion").GetInt32() != (browser.Length == 0 ? 1 : 2)
            || native.Any(t => t.TryGetProperty("browserAccess", out _) || t.GetProperty("kind").GetString() == "browser"))
            throw new InvalidDataException("Unexpected manifest version or Browser metadata on a native target.");
        if (browser.Length == 0) return native;

        var app = native.FirstOrDefault(t => t.GetProperty("role").GetString() == "app");
        var presentation = browser[0];
        if (browser.Length != 1 || app.ValueKind != JsonValueKind.Object
            || presentation.GetProperty("role").GetString() != "app" || presentation.GetProperty("kind").GetString() != "browser"
            || presentation.GetProperty("entryPoint").GetString() != "index.html"
            || presentation.GetProperty("sdkVersion").GetString() != app.GetProperty("sdkVersion").GetString()
            || presentation.GetProperty("views").GetArrayLength() is < 1 or > 32
            || presentation.TryGetProperty("executionRuntime", out _) || presentation.TryGetProperty("targetFramework", out _)
            || presentation.TryGetProperty("avaloniaVersion", out _))
            throw new InvalidDataException("Expected one Browser presentation paired with an Avalonia App.");
        var settingsId = manifest.GetProperty("id").GetString() + ".settings";
        var hasSettings = presentation.GetProperty("views").EnumerateArray().Any(v => v.GetProperty("viewId").GetString() == settingsId);
        var expected = app.GetProperty("requiredHostCapabilities").EnumerateArray().Select(c => c.GetString())
            .Where(c => hasSettings && c == "settings.v1"
                || c is "rpc.v1" or "rpc.consumer-requirements.v1" or "rpc.call-ownership.v1" or "rpc.extended-deadline.v1")
            .Concat(["browser-bridge.v1", "core.v1", "views.v1"]).Order(StringComparer.Ordinal);
        if (!presentation.GetProperty("requiredHostCapabilities").EnumerateArray().Select(c => c.GetString()).SequenceEqual(expected))
            throw new InvalidDataException("Unexpected Browser capabilities.");
        return native;
    }

    public static string GetRuntimePackageId(string projectName)
    {
        using var inventory = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepositoryRoot.FullName, "packages.json")));
        return inventory.RootElement.GetProperty("packages").EnumerateArray()
            .Single(package => Path.GetFileNameWithoutExtension(package.GetProperty("projectPath").GetString()) == projectName)
            .GetProperty("packageId").GetString()!;
    }

    public static IReadOnlyList<RuntimePackageProject> GetRuntimePackageProjects()
    {
        var sourceRoot = Path.Combine(RepositoryRoot.FullName, "src");
        return Directory.EnumerateFiles(sourceRoot, "PackageMetadata.cs", SearchOption.AllDirectories)
            .Where(IsSourceFile)
            .Select(CreateRuntimePackageProject)
            .OrderBy(static project => project.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlySet<string> GetSolutionProjectPaths()
    {
        var solutionPath = Path.Combine(RepositoryRoot.FullName, "Sunder.AgentPackage.slnx");
        var solution = XDocument.Load(solutionPath);
        return solution.Descendants("Project")
            .Select(static element => element.Attribute("Path")?.Value)
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(Path.Combine(RepositoryRoot.FullName, NormalizePath(path!))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsSourceFile(string path)
        => IsSourceFile(path, RepositoryRoot.FullName);

    internal static bool IsSourceFile(string path, string repositoryRoot)
    {
        var relativePath = Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/');
        if (Path.IsPathRooted(relativePath) || relativePath == ".." || relativePath.StartsWith("../", StringComparison.Ordinal))
            return false;
        var normalizedPath = "/" + relativePath;
        return !normalizedPath.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
               && !normalizedPath.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
               && !normalizedPath.Contains("/artifacts/", StringComparison.OrdinalIgnoreCase)
               && !normalizedPath.Contains("/compatibility/", StringComparison.OrdinalIgnoreCase)
               && !normalizedPath.Contains("/Fixtures/PreCanonicalProjects/", StringComparison.OrdinalIgnoreCase);
    }

    private static RuntimePackageProject CreateRuntimePackageProject(string metadataPath)
    {
        var packageDirectory = Path.GetDirectoryName(metadataPath)!;
        var projectPath = Path.GetFullPath(Directory.EnumerateFiles(packageDirectory, "*.csproj", SearchOption.TopDirectoryOnly).Single());
        var project = XDocument.Load(projectPath);
        var name = project.Descendants("AssemblyName")
            .Select(static property => property.Value)
            .SingleOrDefault()
            ?? Path.GetFileNameWithoutExtension(projectPath);
        return new RuntimePackageProject(
            name,
            projectPath,
            metadataPath,
            AppProjectPath: null,
            ProtocolProjectPaths: []);
    }

    private static DirectoryInfo FindRepositoryRoot()
    {
        var startPaths = new[]
            {
                Environment.GetEnvironmentVariable("SUNDER_AGENT_REPOSITORY_ROOT"),
                AppContext.BaseDirectory,
                Environment.CurrentDirectory,
            }
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var startPath in startPaths)
        {
            for (var directory = new DirectoryInfo(startPath); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Sunder.AgentPackage.slnx"))
                    && Directory.Exists(Path.Combine(directory.FullName, "src", "Sunder.Package.Agent")))
                {
                    return directory;
                }
            }
        }

        throw new InvalidOperationException(
            "Could not locate the repository root from SUNDER_AGENT_REPOSITORY_ROOT, the test output, or the working directory.");
    }

    private static string NormalizePath(string path)
        => path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

}
