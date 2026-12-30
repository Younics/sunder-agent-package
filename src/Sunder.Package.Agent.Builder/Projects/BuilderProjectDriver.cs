using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

public sealed partial class BuilderProjectDriver : IBuilderJobDriver
{
    private readonly IBuilderProjectDriverToolchains toolchains;
    private readonly IBuilderLocalProcessRunner processes;
    private readonly BuilderProjectDriverOptions options;
    private readonly BuilderProjectDiscovery discovery;
    private readonly Func<BuilderProjectInspection, string, string, string?, CancellationToken, Task<BuilderProjectInspection>>? saveMetadata;
    private readonly string rid;
    internal BuilderPackageSources? PackageSources { get; init; }

    private async Task<BuilderProjectDriver> ForPackagesAsync(BuilderProjectKind kind, string? entry, IBuilderJobReporter reporter, CancellationToken token)
    {
        if (PackageSources is null) return this;
        var selected = await PackageSources.SelectAsync(kind, entry, reporter, token).ConfigureAwait(false);
        if (selected == options) return this;
        return new(toolchains, processes, selected, discovery, saveMetadata) { PackageSources = PackageSources };
    }

    public BuilderProjectDriver(IBuilderProjectDriverToolchains toolchains, IBuilderLocalProcessRunner processes,
        BuilderProjectDriverOptions options, BuilderProjectDiscovery? discovery = null,
        Func<BuilderProjectInspection, string, string, string?, CancellationToken, Task<BuilderProjectInspection>>? saveMetadata = null)
    {
        this.toolchains = toolchains;
        this.processes = processes;
        this.options = options with
        {
            CacheRootPath = BuilderJobValidation.Absolute(options.CacheRootPath, "Builder tools cache"),
            ProjectMutationLockRootPath = BuilderJobValidation.Absolute(options.ProjectMutationLockRootPath, "Builder project locks"),
        };
        this.discovery = discovery ?? new();
        this.saveMetadata = saveMetadata;
        foreach (var version in new[] { options.DotnetTemplateVersion, options.NodeSdkVersion, options.NodeCreatorVersion })
            if (!SemanticVersion.TryParse(version, out _)) throw new ArgumentException("An exact Sunder package version is required.");
        if (options.CommandTimeout <= TimeSpan.Zero || options.CommandTimeout > TimeSpan.FromMinutes(30)) throw new ArgumentException("Invalid command deadline.");
        foreach (var path in new[] { options.DotnetTemplatePackagePath, options.NuGetConfigPath, options.NodeCreatorPackagePath, options.NodeMetadataToolCliPath }.Where(path => path is not null))
            _ = BuilderJobValidation.Absolute(path!, "Local tooling override");
        foreach (var (name, path) in options.NodePackageOverrides)
        {
            if (name is not ("@younics/sunder-sdk" or "@younics/sunder-package-tool")) throw new ArgumentException("Only Sunder SDK/tool packages can be overridden.");
            _ = BuilderJobValidation.Absolute(path, "Local Node package override");
        }
        if (options.NodeRegistryUri is { } registry && (!Uri.TryCreate(registry, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)) throw new ArgumentException("Invalid Node test registry URI.");
        rid = BuilderToolchainPlatform.Current.DotnetRid;
    }

    public async Task ExecuteAsync(BuilderJobRequest request, IBuilderJobReporter reporter, CancellationToken cancellationToken)
    {
        request = BuilderJobValidation.Normalize(request);
        cancellationToken.ThrowIfCancellationRequested();
        var toolchainProgress = new ToolchainStatusProgress(reporter);
        if (request.Operation == "ensure-sdk")
        {
            reporter.Update(new() { Phase = BuilderJobPhase.CheckingSdk });
            var installed = await toolchains.EnsureAsync(request.Kind, request.ProjectFolder, toolchainProgress, cancellationToken).ConfigureAwait(false);
            reporter.Update(new() { Installation = installed, Message = $"{(request.Kind == BuilderProjectKind.Dotnet ? ".NET SDK" : "Node.js")} {installed.Version} is ready." });
            return;
        }
        if (request.Operation == "repair-sdk")
        {
            var repaired = await toolchains.RepairAsync(request.Installation!, toolchainProgress, cancellationToken).ConfigureAwait(false);
            reporter.Update(new() { Installation = repaired, Message = "Toolchain repaired." });
            return;
        }
        if (request.Operation == "remove-sdk")
        {
            await toolchains.RemoveAsync(request.Installation!, toolchainProgress, cancellationToken).ConfigureAwait(false);
            reporter.Update(new() { Message = "Managed toolchain removed." });
            return;
        }
        using var mutation = AcquireProjectMutation(request.ProjectFolder!);
        if (request.Operation == "create")
        {
            await CreateAsync(request, reporter, cancellationToken).ConfigureAwait(false);
            return;
        }
        var project = await InspectAsync(request, cancellationToken).ConfigureAwait(false);
        if (request.Operation != "save-metadata" && request.Expected is { } expected
            && (project.SourceRevision != expected.SourceRevision || project.PackageId != expected.PackageId
                || project.Kind != expected.Kind || !string.Equals(project.EntryPoint, expected.EntryPoint, StringComparison.Ordinal)))
            throw new BuilderProjectConflictException("Project identity or source metadata changed after the accepted operation was prepared. Inspect the current project before starting another build.");
        reporter.Update(new() { Project = project, Message = "Project source inspected." });
        if (request.Operation == "upgrade-toolchain")
        {
            await using var tools = await toolchains.SelectAsync(project.Kind, null, null, toolchainProgress, cancellationToken).ConfigureAwait(false);
            var upgraded = await BuilderProjectToolchainUpgrade.UpgradeAsync(project, tools.Installation, cancellationToken).ConfigureAwait(false);
            reporter.Update(new() { Project = upgraded, Installation = tools.Installation, Message = "Development pins upgraded. Target frameworks and package dependencies were not changed." });
            return;
        }
        if (request.Operation == "save-metadata")
        {
            reporter.Update(new() { Phase = BuilderJobPhase.EditingMetadata });
            if (!project.CanEditDisplayName) throw new InvalidOperationException(project.ReadOnlyReason ?? "Project metadata is read-only.");
            if (request.PackageId != project.PackageId && !project.CanEditPackageId)
                throw new InvalidOperationException(project.PackageIdReadOnlyReason ?? "The package ID is read-only.");
            IBuilderProjectDriverSelection? selection = null;
            try
            {
                if (project.Kind == BuilderProjectKind.Node && project.RequiresNodeToolingForIdEdit && project.PackageId != request.PackageId)
                {
                    selection = await toolchains.SelectAsync(project.Kind, project.ProjectFolder, null, toolchainProgress, cancellationToken).ConfigureAwait(false);
                    reporter.Update(new() { Installation = selection.Installation });
                }
                var saved = saveMetadata is not null
                    ? await saveMetadata(request.Expected!, request.DisplayName!, request.PackageId!, selection?.Installation.ExecutablePath, cancellationToken).ConfigureAwait(false)
                    : await new BuilderProjectMetadataService(selection?.Installation.ExecutablePath ?? "", options.NodeMetadataToolCliPath,
                        selection?.CreateProcess([], project.ProjectFolder).Environment, reporter)
                        .SaveAsync(request.Expected!, request.DisplayName!, request.PackageId!, cancellationToken).ConfigureAwait(false);
                reporter.Update(new() { Project = saved, Message = "Source metadata saved. Rebuild to regenerate development output." });
            }
            finally { if (selection is not null) await selection.DisposeAsync().ConfigureAwait(false); }
            return;
        }
        var driver = project.Kind == BuilderProjectKind.Node && request.Operation != "setup"
            ? this : await ForPackagesAsync(project.Kind, project.EntryPoint, reporter, cancellationToken).ConfigureAwait(false);
        await driver.RunProjectAsync(request, project, reporter, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunProjectAsync(BuilderJobRequest request, BuilderProjectInspection project, IBuilderJobReporter reporter, CancellationToken cancellationToken)
    {
        await using var lease = await toolchains.SelectAsync(project.Kind, project.ProjectFolder, null, new ToolchainStatusProgress(reporter), cancellationToken).ConfigureAwait(false);
        reporter.Update(new() { Installation = lease.Installation });
        project = await EvaluateTargetAsync(project, lease, reporter, cancellationToken,
            request.Operation == "archive" ? "Release" : "Debug").ConfigureAwait(false);
        if (request.Operation == "setup")
            await RestoreAsync(project, lease, reporter, cancellationToken).ConfigureAwait(false);
        if (request.Operation == "archive")
            await ArchiveAsync(project, lease, reporter, cancellationToken).ConfigureAwait(false);
        else
        {
            await BuildAsync(project, lease, reporter, requireApp: false, cancellationToken, restore: request.Operation != "setup").ConfigureAwait(false);
            reporter.Update(new() { Message = request.Operation == "setup" ? "Setup complete; development package is ready." : "Development build completed. Use Hotreload to apply it to a loaded package." });
        }
    }

    private async Task<BuilderProjectInspection> InspectAsync(BuilderJobRequest request, CancellationToken token)
    {
        // Before approval, genuine input aliases may capture physical spelling.
        // An expected inspection already carries its captured identity instead.
        var folder = request.Expected is null ? BuilderPhysicalPath.ReadExisting(request.ProjectFolder!) : request.ProjectFolder;
        var project = await discovery.InspectAsync(request.EntryPoint!, token).ConfigureAwait(false);
        if (project.Kind != request.Kind || !string.Equals(project.ProjectFolder, folder, StringComparison.Ordinal))
            throw new ArgumentException("The selected project does not match the job request.");
        if (request.Expected is { } expected && expected.SourceRevision != project.SourceRevision)
            throw new BuilderProjectConflictException("Project source changed since the last inspection. Reload it before retrying.");
        BuilderProjectSource.ValidateId(project.PackageId);
        return project;
    }

    private async Task RestoreAsync(BuilderProjectInspection project, IBuilderProjectDriverSelection selection, IBuilderJobReporter reporter, CancellationToken token)
    {
        reporter.Update(new() { Phase = BuilderJobPhase.Restoring, Message = "Restoring project dependencies." });
        if (project.Kind == BuilderProjectKind.Dotnet)
        {
            await RunAsync(selection, RestoreArguments(project), project.ProjectFolder, reporter, token).ConfigureAwait(false);
        }
        else
        {
            var locked = BuilderPackageSources.HasNpmLock(project.ProjectFolder);
            var archives = options.NodePackageOverrides.Values.ToList();
            if (options.NodeCreatorPackagePath is { } creator) archives.Add(creator);
            var local = !locked && PackageSources is not null && archives.Count != 0;
            if (local)
                await RunAsync(selection, ["install", "--no-save", "--no-audit", "--no-fund", .. archives], project.ProjectFolder, reporter, token, npm: true).ConfigureAwait(false);
            // npm --no-save preserves the authored pins. Let npm record the actual tarballs and integrity in its new lock without rerunning scripts.
            await RunAsync(selection, [locked ? "ci" : "install", "--no-audit", "--no-fund", .. local ? new[] { "--ignore-scripts" } : []],
                project.ProjectFolder, reporter, token, npm: true).ConfigureAwait(false);
        }
    }

    private async Task<string> BuildAsync(BuilderProjectInspection project, IBuilderProjectDriverSelection selection,
        IBuilderJobReporter reporter, bool requireApp, CancellationToken token, bool restore = true)
    {
        var output = BuilderProjectDriverOutputs.DevelopmentFolder(project, "Debug");
        reporter.Update(new() { Phase = BuilderJobPhase.Building, Message = "Building the current-platform development package." });
        if (project.Kind == BuilderProjectKind.Dotnet)
        {
            // MSBuild's -restore performs restore then a fresh build evaluation in one
            // invocation. Use the direct CLI entry point: dotnet build splits out restore
            // when TargetFramework is explicit. Setup/create already restored with the
            // same build properties.
            // MSBuild remains responsible for current inputs, custom targets and package policy.
            await RunAsync(selection, BuildArguments(project, restore), project.ProjectFolder, reporter, token).ConfigureAwait(false);
        }
        else
        {
            BuilderProjectDriverOutputs.RequireScript(project.ProjectFolder, BuilderProjectDriverOutputs.NodeDevelopmentScript);
            await RunAsync(selection, ["run", BuilderProjectDriverOutputs.NodeDevelopmentScript], project.ProjectFolder, reporter, token, npm: true).ConfigureAwait(false);
        }
        reporter.Update(new() { Phase = BuilderJobPhase.Validating });
        var identity = await BuilderProjectDriverOutputs.ValidateDevelopmentAsync(output, project, rid, requireApp, token).ConfigureAwait(false);
        reporter.Update(new() { Phase = BuilderJobPhase.BuildReady, LastSuccessfulBuildAtUtc = DateTimeOffset.UtcNow,
            Project = await discovery.InspectAsync(project.EntryPoint, token).ConfigureAwait(false), DevelopmentFolder = output, DevelopmentContentIdentity = identity });
        return output;
    }

    private async Task ArchiveAsync(BuilderProjectInspection project, IBuilderProjectDriverSelection selection, IBuilderJobReporter reporter, CancellationToken token)
    {
        reporter.Update(new() { Phase = BuilderJobPhase.Packaging, Message = "Checking reviewed public APIs, freezing current contracts, and creating the package archive." });
        var archive = BuilderProjectDriverOutputs.ArchivePath(project);
        if (project.Kind == BuilderProjectKind.Dotnet)
        {
            await RunAsync(selection, ["msbuild", project.EntryPoint, "-restore", "-t:CheckSunderContracts;FreezeSunderContracts;PackSunderPackage",
                "-p:Configuration=Release", .. BuildProperties(project, "Release"), "-p:SunderPackageOutputPath=" + EscapeProperty(archive)],
                project.ProjectFolder, reporter, token).ConfigureAwait(false);
        }
        else
        {
            foreach (var script in new[] { "contracts:check", "contracts:freeze", "package" })
            {
                BuilderProjectDriverOutputs.RequireScript(project.ProjectFolder, script);
                await RunAsync(selection, ["run", script], project.ProjectFolder, reporter, token, npm: true).ConfigureAwait(false);
            }
        }
        var current = await discovery.InspectAsync(project.EntryPoint, token).ConfigureAwait(false);
        if (current.PackageId != project.PackageId || current.Kind != project.Kind || BuilderProjectDriverOutputs.ArchivePath(current) != archive)
            throw new BuilderProjectConflictException("Project identity or archive location changed during packaging.");
        var hash = await BuilderProjectDriverOutputs.ValidateArchiveAsync(archive, project, rid, token).ConfigureAwait(false);
        reporter.Report($"Validated archive SHA-256: {hash}\n");
        reporter.Update(new() { ArchivePath = archive, Project = current,
            Message = "Package archive created. It is ready for a separate Registry publication." });
    }

    private string[] BuildProperties(BuilderProjectInspection project, string configuration)
    {
        var projectName = Path.GetFileNameWithoutExtension(project.EntryPoint);
        var hasLock = File.Exists(Path.Combine(project.ProjectFolder, "packages.lock.json"))
            || File.Exists(Path.Combine(project.ProjectFolder, $"packages.{projectName}.lock.json"));
        return ["-p:RuntimeIdentifier=" + rid, "-p:UseSharedCompilation=false", "-p:UseRazorBuildServer=false",
            "-p:SunderPackageComposedOutputRoot=" + EscapeProperty(Path.GetDirectoryName(BuilderProjectDriverOutputs.DevelopmentFolder(project, configuration))!),
            .. options.NuGetConfigPath is { } config ? new[] { "-p:RestoreConfigFile=" + EscapeProperty(config) } : [],
            .. hasLock ? new[] { "-p:RestoreLockedMode=true" } : []];
    }

    private string[] BuildArguments(BuilderProjectInspection project, bool restore) =>
        ["msbuild", project.EntryPoint, .. restore ? new[] { "-restore" } : [], "--disable-build-servers", "-p:Configuration=Debug",
            "-p:RestoreDisableParallel=true", .. BuildProperties(project, "Debug")];

    private string[] RestoreArguments(BuilderProjectInspection project) =>
        ["restore", project.EntryPoint, "--disable-parallel", "--disable-build-servers", "-p:Configuration=Debug", .. BuildProperties(project, "Debug"),
             .. options.NuGetConfigPath is { } config ? new[] { "--configfile", config } : []];

    private async Task<BuilderProjectInspection> EvaluateTargetAsync(BuilderProjectInspection project,
        IBuilderProjectDriverSelection selection, IBuilderJobReporter reporter, CancellationToken token, string configuration = "Debug")
    {
        if (project.Kind != BuilderProjectKind.Dotnet) return project;
        var result = await RunAsync(selection, ["msbuild", project.EntryPoint, "-getProperty:TargetFramework",
            "-p:Configuration=" + configuration, "-p:RuntimeIdentifier=" + rid, "-nologo"],
            project.ProjectFolder, reporter, token).ConfigureAwait(false);
        var framework = result.StandardOutput.Trim();
        if (framework != BuilderProjectDriverOutputs.SupportedFramework)
            throw new InvalidDataException($"Set the project's TargetFramework to {BuilderProjectDriverOutputs.SupportedFramework} before building in Package Maker.");
        return project with { TargetFramework = framework };
    }

    private static string EscapeProperty(string value)
    {
        foreach (var character in new[] { '%', ';', ',', '$', '@', '(', ')', '\'', '*', '?' })
            value = value.Replace(character.ToString(), "%" + ((int)character).ToString("X2", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return value;
    }

    private async Task<BuilderLocalProcessResult> RunAsync(IBuilderProjectDriverSelection selection, IReadOnlyList<string> arguments, string directory,
        IBuilderJobReporter reporter, CancellationToken token, bool npm = false, string? cliHome = null)
    {
        var request = CreateProcess(selection, arguments, directory, npm, cliHome);
        var result = await processes.RunAsync(request, new ProcessStatusProgress(reporter), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.ExitCode != 0)
        {
            if (result.CombinedOutput.Contains("has unverifiable ownership evidence", StringComparison.Ordinal))
                throw new InvalidOperationException("A generated-output lock has unverifiable ownership evidence. Stop other builds/watchers and inspect the exact lock in the command output before moving it aside. Do not delete the generated output.");
            if (result.CombinedOutput.Contains("waiting for generated output lock", StringComparison.Ordinal))
                throw new InvalidOperationException("The command timed out waiting for a generated-output lock. Another build or watcher may still be using these files. Inspect the exact lock in the command output before retrying.");
            var command = (npm ? "npm" : Path.GetFileName(selection.Installation.ExecutablePath)) + " " + arguments[0];
            if (arguments[0] == "new" && arguments.Count > 1) command += " " + arguments[1];
            // The process runner streams stdout/stderr into Output. Keep the error summary
            // concise instead of copying the same stack trace into status and error surfaces.
            var message = $"{command} failed (exit code {result.ExitCode}). See the command output for details.";
            throw new InvalidOperationException(message);
        }
        return result;
    }

    private BuilderLocalProcessRequest CreateProcess(IBuilderProjectDriverSelection selection, IReadOnlyList<string> arguments, string directory,
        bool npm = false, string? cliHome = null)
    {
        var request = selection.CreateProcess(arguments, directory, npm);
        var environment = new Dictionary<string, string?>(request.Environment, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            ["NUGET_PACKAGES"] = Path.Combine(options.CacheRootPath, "nuget-packages"), ["NO_COLOR"] = "1", ["TERM"] = "dumb",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1",
            // The Avalonia collector detaches from MSBuild and would outlive the job/SDK lease.
            ["AVALONIA_TELEMETRY_OPTOUT"] = "1",
        };
        if (cliHome is not null) environment["DOTNET_CLI_HOME"] = cliHome;
        if (options.NuGetConfigPath is { } config)
        {
            BuilderLocalNuGet.ConfigureSdkResolverEnvironment(options, environment, cliHome);
            environment["RestoreConfigFile"] = config;
            environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(options.CacheRootPath, "nuget-http");
            environment["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(options.CacheRootPath, "nuget-plugins");
            environment["NUGET_SCRATCH"] = Path.Combine(options.CacheRootPath, "nuget-scratch");
            environment["NUGET_FALLBACK_PACKAGES"] = null;
        }
        if (options.NodeRegistryUri is not null) environment["NPM_CONFIG_REGISTRY"] = options.NodeRegistryUri;
        if (npm && arguments[0] is "install" or "ci")
            environment["npm_config_@younics:registry"] = options.NodeRegistryUri ?? "https://registry.npmjs.org/";
        return request with { Environment = environment, Timeout = options.CommandTimeout, MaximumCapturedCharacters = 16 * 1024 };
    }

    // SDK progress describes the current phase/download sample; process output is an
    // append-only stream. A synchronous adapter preserves ordering through the final
    // Ready update (Progress<T> could dispatch an older sample after completion).
    private sealed class ToolchainStatusProgress(IBuilderJobReporter reporter) : IProgress<string>
    {
        public void Report(string value) => reporter.Update(new() { Message = value });
    }

}
