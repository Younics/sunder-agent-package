using System.Text.Json;
using System.Runtime.InteropServices;
using System.Reflection;
using Sunder.Sdk.Compatibility;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class GeneratedPackageManifestTests
{
    [Fact]
    [Trait("Lane", "PackageCompatibility")]
    public void WorkerPackages_GenerateExpectedSdkCompatibilityMetadata()
    {
        var runtimePackages = AgentPackageRepositoryInventory.GetRuntimePackageProjects()
            .ToArray();
        using var inventoryDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            AgentPackageRepositoryInventory.RepositoryRoot.FullName,
            "packages.json")));
        var expectedCapabilities = inventoryDocument.RootElement.GetProperty("capabilities");
        var releaseTitles = inventoryDocument.RootElement.GetProperty("packages")
            .EnumerateArray()
            .Where(static package => package.GetProperty("artifactType").GetString() == "sunderpkg")
            .ToDictionary(
                static package => package.GetProperty("packageId").GetString()!,
                static package => package.GetProperty("releaseTitle").GetString()!,
                StringComparer.Ordinal);

        Assert.Equal(CurrentContractInventory.Packages.Select(package => package.PackageId).Order(StringComparer.Ordinal),
            runtimePackages.Select(package => package.FamilyId).Order(StringComparer.Ordinal));

        foreach (var package in runtimePackages)
        {
            var sourceQualifiedTargetPath = Path.Combine(
                package.DirectoryPath,
                "bin",
                CanonicalPackageRoles.Configuration,
                "net11.0",
                "sunder-targets",
                RuntimeInformation.RuntimeIdentifier);
            var manifestPath = Path.Combine(
                sourceQualifiedTargetPath,
                "sunder-dev",
                "manifest",
                "sunder-package.json");

            Assert.True(File.Exists(manifestPath), $"Generated manifest was not found for {package.Name}: {manifestPath}");
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;
            Assert.Equal(1, root.GetProperty("archiveFormatVersion").GetInt32());
            Assert.Equal(1, root.GetProperty("manifestVersion").GetInt32());
            var packageId = root.GetProperty("id").GetString()!;
            Assert.Equal(package.FamilyId, packageId);
            Assert.Equal(package.Version, root.GetProperty("version").GetString());
            Assert.Equal(releaseTitles[packageId], root.GetProperty("name").GetString());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("summary").GetString()));
            Assert.Equal("assets/icon.png", root.GetProperty("icon").GetString());
            if (packageId is "younics.ai.agent" or "younics.ai.agent.mcp")
            {
                var observedDescriptor = CurrentPublicRpcDescriptors.Get("younics.ai.agent.tool.execution.observed");
                var observedBundle = Assert.Single(
                    root.GetProperty("contractBundles").EnumerateArray(),
                    static bundle => bundle.GetProperty("contractId").GetString()
                        == "younics.ai.agent.tool.execution.observed");
                Assert.Equal(observedDescriptor.Version, observedBundle.GetProperty("version").GetString());
                var descriptorPath = observedBundle.GetProperty("descriptorPath").GetString()!;
                var descriptorFile = Path.Combine(sourceQualifiedTargetPath, "sunder-dev", "payload", "shared",
                    descriptorPath.Replace('/', Path.DirectorySeparatorChar));
                Assert.Equal(
                    observedDescriptor.GetCanonicalUtf8(),
                    File.ReadAllBytes(descriptorFile));
                Assert.Equal(
                    observedDescriptor.Sha256,
                    observedBundle.GetProperty("descriptorSha256").GetString());
                Assert.Equal(
                    observedDescriptor.AbiSha256,
                    observedBundle.GetProperty("abiSha256").GetString());
                Assert.Equal("public", observedBundle.GetProperty("exposure").GetString());
            }
            if (packageId == "younics.ai.agent")
            {
                var observedUse = Assert.Single(
                    root.GetProperty("usesContracts").EnumerateArray(),
                    static use => use.GetProperty("contractId").GetString()
                        == "younics.ai.agent.tool.execution.observed");
                Assert.False(observedUse.GetProperty("required").GetBoolean());
                Assert.Equal(
                    ["discover", "invoke", "subscribe"],
                    observedUse.GetProperty("actions").EnumerateArray()
                        .Select(static action => action.GetString()!)
                        .ToArray());
            }
            if (packageId == "younics.ai.agent.mcp")
            {
                var observedProvider = Assert.Single(
                    root.GetProperty("provides").EnumerateArray(),
                    static provider => provider.GetProperty("providerId").GetString() == "mcp.tools.observed");
                Assert.Equal(
                    "younics.ai.agent.tool.execution.observed",
                    observedProvider.GetProperty("contractId").GetString());
                Assert.Equal(CurrentPublicRpcDescriptors.Get("younics.ai.agent.tool.execution.observed").Version,
                    observedProvider.GetProperty("contractVersion").GetString());
                Assert.Equal("runtime", observedProvider.GetProperty("role").GetString());
                Assert.Equal("public", observedProvider.GetProperty("audience").GetString());
            }
            var dependencies = root.GetProperty("dependsOn").EnumerateArray().ToArray();
            if (packageId == "younics.ai.agent")
            {
                Assert.Empty(dependencies);
            }
            else
            {
                var baseAgent = Assert.Single(dependencies);
                Assert.Equal("younics.ai.agent", baseAgent.GetProperty("packageId").GetString());
                using var contractLock = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(package.DirectoryPath, "sunder-contracts.lock.json")));
                var selection = contractLock.RootElement.GetProperty("packageArtifacts").GetProperty("younics.ai.agent");
                Assert.Equal(selection.GetProperty("requestedVersionRange").GetString(), baseAgent.GetProperty("versionRange").GetString());
                Assert.Equal(packageId == "younics.sunder.package.maker" ? "optional" : "required", baseAgent.GetProperty("presence").GetString());
            }
            var expected = expectedCapabilities.GetProperty(packageId)
                .EnumerateArray()
                .Select(static capability => capability.GetString()!)
                .ToHashSet(StringComparer.Ordinal);
            var targets = root.GetProperty("targets").EnumerateArray().ToArray();
            Assert.NotEmpty(targets);
            Assert.All(targets, target => Assert.Contains(target.GetProperty("role").GetString(), new[] { "app", "runtime" }));
            var workerTarget = Assert.Single(targets, target => target.GetProperty("role").GetString() == "runtime");
            Assert.Equal("worker", workerTarget.GetProperty("kind").GetString());
            Assert.Equal(RuntimeInformation.RuntimeIdentifier, workerTarget.GetProperty("rid").GetString());
            Assert.Equal($"lib/{package.Name}.dll", workerTarget.GetProperty("entryPoint").GetString());
            var appTarget = targets.Where(target => target.GetProperty("role").GetString() == "app").ToArray();
            var packagePolicy = CurrentContractInventory.Owner(packageId);
            if (!packagePolicy.HasApp)
            {
                Assert.Empty(appTarget);
                Assert.Single(targets);
            }
            else
            {
                var app = Assert.Single(appTarget);
                Assert.Equal(2, targets.Length);
                Assert.Equal("avalonia", app.GetProperty("kind").GetString());
                Assert.Equal(RuntimeInformation.RuntimeIdentifier, app.GetProperty("rid").GetString());
                Assert.Equal($"lib/{package.Name}.App.dll", app.GetProperty("entryPoint").GetString());
            }
            var executionRuntime = workerTarget.GetProperty("executionRuntime");
            Assert.Equal("sunder.runtime.dotnet", executionRuntime.GetProperty("id").GetString());
            Assert.Equal(">=11.0.0 <12.0.0", executionRuntime.GetProperty("versionRange").GetString());
            Assert.Equal("sunder.dotnet-worker-module.v1", executionRuntime.GetProperty("moduleAbi").GetString());
            foreach (var target in targets)
            {
                // NuGet references report the package version; source references can
                // include informational build metadata. Release/prerelease must match.
                Assert.Equal(typeof(SunderSdkCapabilities).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0],
                    target.GetProperty("sdkVersion").GetString()!.Split('+')[0]);
                var capabilities = target.GetProperty("requiredHostCapabilities")
                    .EnumerateArray()
                    .Select(static capability => capability.GetString()!)
                    .ToArray();
                Assert.All(capabilities, capability => Assert.Contains(capability, expected));
                Assert.Contains(SunderSdkCapabilities.RpcV1, capabilities, StringComparer.Ordinal);
                Assert.Contains("core.v1", capabilities, StringComparer.Ordinal);
                Assert.Contains("packaging.v1", capabilities, StringComparer.Ordinal);
                Assert.DoesNotContain(capabilities, capability => capability.StartsWith("sdk-baseline-", StringComparison.Ordinal));
                Assert.Equal(packageId == "younics.ai.agent.execution.local" && target.GetProperty("role").GetString() == "app",
                    capabilities.Contains(SunderSdkCapabilities.SystemPermissionsV1, StringComparer.Ordinal));
                if (target.GetProperty("role").GetString() == "runtime")
                {
                    Assert.Equal(packageId == "younics.ai.agent.execution.docker",
                        capabilities.Contains(SunderSdkCapabilities.DockerEnvironmentV1, StringComparer.Ordinal));
                    Assert.Contains("worker-protocol.v2", capabilities, StringComparer.Ordinal);
                    Assert.Contains("worker-framework-selection.v1", capabilities, StringComparer.Ordinal);
                    Assert.DoesNotContain("runtime-operations.v1", capabilities, StringComparer.Ordinal);
                    Assert.DoesNotContain("runtime-invocation-errors.v1", capabilities, StringComparer.Ordinal);
                    Assert.DoesNotContain(SunderSdkCapabilities.ThemingV1, capabilities, StringComparer.Ordinal);
                    Assert.DoesNotContain(SunderSdkCapabilities.AppStateUpdatesV1, capabilities, StringComparer.Ordinal);
                }
                else
                {
                    Assert.DoesNotContain(SunderSdkCapabilities.DockerEnvironmentV1, capabilities, StringComparer.Ordinal);
                    Assert.Contains("app-bridge.v1", capabilities, StringComparer.Ordinal);
                    Assert.Equal("12.2.2", target.GetProperty("avaloniaVersion").GetString()!.Split('+')[0]);
                    Assert.Contains(SunderSdkCapabilities.ThemingV1, capabilities, StringComparer.Ordinal);
                    Assert.DoesNotContain("worker-protocol.v2", capabilities, StringComparer.Ordinal);
                    Assert.DoesNotContain("worker-framework-selection.v1", capabilities, StringComparer.Ordinal);
                    Assert.Equal(packageId == "younics.sunder.package.maker",
                        capabilities.Contains(SunderSdkCapabilities.AppStateUpdatesV1, StringComparer.Ordinal));
                }
            }

            var canonicalCapabilities = root.GetProperty("targets")
                .EnumerateArray()
                .SelectMany(static target => target.GetProperty("requiredHostCapabilities").EnumerateArray()
                    .Select(static capability => capability.GetString()!))
                .ToHashSet(StringComparer.Ordinal);
            Assert.True(
                expected.SetEquals(canonicalCapabilities),
                $"{packageId} canonical capabilities differ. Missing: "
                + $"{string.Join(", ", expected.Except(canonicalCapabilities).Order(StringComparer.Ordinal))}. "
                + $"Unexpected: {string.Join(", ", canonicalCapabilities.Except(expected).Order(StringComparer.Ordinal))}.");
            var avaloniaSdkPath = Path.Combine(
                sourceQualifiedTargetPath,
                "sunder-dev",
                "payload",
                "shared",
                "lib",
                "Sunder.Sdk.Avalonia.dll");
            Assert.False(File.Exists(avaloniaSdkPath), $"Host-shared Avalonia SDK assembly was emitted for {package.Name}: {avaloniaSdkPath}");

            var payloadRoot = Path.Combine(
                sourceQualifiedTargetPath,
                "sunder-dev",
                "payload");
            var workerRoot = Path.Combine(
                payloadRoot,
                "runtime",
                RuntimeInformation.RuntimeIdentifier);
            Assert.True(Directory.Exists(workerRoot), $"Worker payload was not found for {package.Name}: {workerRoot}");
            var sharedRoot = Path.Combine(payloadRoot, "shared");
            Assert.True(Directory.Exists(sharedRoot), $"Shared payload was not found for {package.Name}: {sharedRoot}");
            var forbiddenWorkerFiles = new[] { workerRoot, sharedRoot }
                .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                .Select(Path.GetFileName)
                .Where(static fileName => fileName is not null &&
                    (fileName.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)
                     || fileName.StartsWith("CommunityToolkit", StringComparison.OrdinalIgnoreCase)
                     || fileName.StartsWith("LiveMarkdown", StringComparison.OrdinalIgnoreCase)
                     || fileName.Contains("AvaloniaEdit", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            Assert.Empty(forbiddenWorkerFiles);

            var entryPoint = workerTarget.GetProperty("entryPoint").GetString()!;
            var modulePath = Path.Combine(
                workerRoot,
                entryPoint.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(modulePath), $"Worker managed module was not found for {package.Name}: {modulePath}");
            Assert.Equal(".dll", Path.GetExtension(modulePath));
            var moduleBase = modulePath[..^".dll".Length];
            Assert.False(File.Exists(moduleBase), $"Obsolete Worker apphost was emitted for {package.Name}: {moduleBase}");
            Assert.False(File.Exists(moduleBase + ".exe"), $"Obsolete Worker apphost was emitted for {package.Name}: {moduleBase}.exe");
            // The archive contains a hosted managed module. Standalone development
            // launch metadata belongs to the qualified generated Worker output.
            var developmentModuleBase = Path.GetFullPath(Path.Combine(sourceQualifiedTargetPath,
                "..", "..", "sunder-roles", "worker", RuntimeInformation.RuntimeIdentifier, package.Name));
            Assert.Equal(File.ReadAllBytes(developmentModuleBase + ".dll"), File.ReadAllBytes(modulePath));
            var runtimeConfigPath = developmentModuleBase + ".runtimeconfig.json";
            var dependencyManifestPath = developmentModuleBase + ".deps.json";
            Assert.True(File.Exists(runtimeConfigPath), $"Worker runtimeconfig was not found for {package.Name}: {runtimeConfigPath}");
            Assert.True(File.Exists(dependencyManifestPath), $"Worker dependency manifest was not found for {package.Name}: {dependencyManifestPath}");
            using var runtimeConfig = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));
            var runtimeOptions = runtimeConfig.RootElement.GetProperty("runtimeOptions");
            Assert.Equal("net11.0", runtimeOptions.GetProperty("tfm").GetString());
            Assert.False(runtimeOptions.TryGetProperty("includedFrameworks", out _));
            var framework = runtimeOptions.GetProperty("framework");
            Assert.Equal("Microsoft.NETCore.App", framework.GetProperty("name").GetString());
            Assert.StartsWith("11.", framework.GetProperty("version").GetString(), StringComparison.Ordinal);
            using var dependencyManifest = JsonDocument.Parse(File.ReadAllText(dependencyManifestPath));
            Assert.Equal(
                $".NETCoreApp,Version=v11.0/{RuntimeInformation.RuntimeIdentifier}",
                dependencyManifest.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString());

            if (expected.Contains(SunderSdkCapabilities.StacksRpcV1, StringComparer.Ordinal))
            {
                var stackSdkPath = Path.Combine(
                    sourceQualifiedTargetPath,
                    "sunder-dev",
                    "payload",
                    "shared",
                    "lib",
                    "Sunder.Sdk.Stacks.dll");
                Assert.False(File.Exists(stackSdkPath), $"Host-shared Stack SDK assembly was emitted for {package.Name}: {stackSdkPath}");
            }
        }
    }

    internal static IReadOnlySet<string> CoveredProjectPaths
        => AgentPackageRepositoryInventory.GetRuntimePackageProjects()
            .Select(static package => package.ProjectPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

}
