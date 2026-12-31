using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class CurrentCompatibilityTests
{
    [Fact]
    public void SourceInventory_ExclusionsAreRepositoryRelativeAndRetainProtectedBoundaries()
    {
        foreach (var root in new[]
                 {
                     AgentPackageRepositoryInventory.RepositoryRoot.FullName,
                     Path.Combine(Path.GetTempPath(), "artifacts", "bin", "obj", "compatibility", "checkout"),
                 })
        {
            Assert.True(AgentPackageRepositoryInventory.IsSourceFile(Path.Combine(root, "src", "Package", "Source.cs"), root));
            Assert.True(AgentPackageRepositoryInventory.IsSourceFile(Path.Combine(root, "src", "Package", "binary", "Source.cs"), root));
            foreach (var relative in new[]
                     {
                         "src/Package/bin/Generated.cs", "src/Package/obj/Generated.cs",
                         "artifacts/Source.cs", "compatibility/Source.cs",
                         "tests/Fixtures/PreCanonicalProjects/Source.cs", "../sibling/Source.cs",
                     })
                Assert.False(AgentPackageRepositoryInventory.IsSourceFile(
                    Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))), root));
        }
    }

    [Fact]
    public void CurrentTopology_HasCanonicalProjectsAndExplicitGeneratedRoleReferences()
    {
        var root = RegressionTestRpcDescriptors.RepositoryRoot;
        using var inventory = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "packages.json")));
        CurrentContractInventory.AssertPackageInventory(inventory.RootElement);
        var solution = XDocument.Load(Path.Combine(root, "Sunder.AgentPackage.slnx"));
        var expectedProjects = CurrentContractInventory.Packages.Select(value => value.ProjectPath)
            .Append("src/Sunder.Agent.Execution.Common/Sunder.Agent.Execution.Common.csproj").Order(StringComparer.Ordinal);
        Assert.Equal(expectedProjects, Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(AgentPackageRepositoryInventory.IsSourceFile).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal));
        foreach (var entry in solution.Descendants("Project"))
            Assert.True(File.Exists(Path.Combine(root, entry.Attribute("Path")!.Value.Replace('\\', '/'))), $"Stale solution entry: {entry}");
        foreach (var package in CurrentContractInventory.Packages)
        {
            Assert.Single(solution.Descendants("Project"), value => value.Attribute("Path")!.Value.Replace('\\', '/') == package.ProjectPath);
            var project = XDocument.Load(Path.Combine(root, package.ProjectPath));
            Assert.Equal("Sunder.Package.Build", project.Root!.Attribute("Sdk")!.Value);
            Assert.Empty(project.Descendants("SunderPackageFamilyId"));
            Assert.Equal(package.HasApp ? new[] { "true" } : [], project.Descendants("SunderSdkAvaloniaReference").Select(value => value.Value));
            Assert.Contains($"Id = \"{package.PackageId}\"", File.ReadAllText(Path.Combine(root, package.SourceDirectory, "PackageMetadata.cs")), StringComparison.Ordinal);
            foreach (var name in new[] { "SunderPackageRole", "SunderPackageAppProject", "SunderPackagePrimaryProject", "SunderRpcBinding", "SunderRpcProvider", "SunderUsesContract", "SunderContractBundle", "Target", "ProjectReference" })
                Assert.Empty(project.Descendants(name));
            var excludedPresentation = package.Key switch
            {
                "agent-builder" or "agent-execution-docker" or "agent-execution-local" or "agent-memory-semantic" or "agent-skills"
                    => new[] { "CapabilitySelectionState.cs", "ModelBindingEditorState.cs", "ProviderModelLoader.cs", "AgentToolPresentationMarkdown.cs" },
                "agent-mcp" => ["CapabilitySelectionState.cs", "ModelBindingEditorState.cs", "ProviderModelLoader.cs"],
                _ => [],
            };
            var exclusions = excludedPresentation.Select(name => "../Sunder.Package.Agent.Shared/Presentation/" + name).ToArray();
            if (package.Key == "agent-builder") AssertMakerSourceSelection(project, exclusions);
            else Assert.Equal(exclusions.Order(StringComparer.Ordinal), Removed(project.Descendants("Compile")));
            foreach (var name in new[] { "SelfContained", "UseAppHost", "PublishSingleFile", "PublishTrimmed", "EnableRuntimePackDownload",
                         "EnableAppHostPackDownload", "RuntimeIdentifiers", "SunderPackageProject", "SunderSdkWorkerReference", "OutputType" })
                Assert.Empty(project.Descendants(name));
            foreach (var directory in new[] { "src", package.SourceDirectory })
                foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
                    Assert.False(File.Exists(Path.Combine(root, directory, name)), $"Unexpected nested build override: {directory}/{name}");
        }
        foreach (var path in new[] { "src", "tests" }.SelectMany(directory => Directory.EnumerateFiles(Path.Combine(root, directory), "*", SearchOption.AllDirectories))
                     .Where(AgentPackageRepositoryInventory.IsSourceFile).Where(path => Path.GetExtension(path) is ".csproj" or ".props" or ".targets"))
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("PreCanonicalProjects", text, StringComparison.Ordinal);
            Assert.DoesNotContain("compatibility/identity-migration", text.Replace('\\', '/'), StringComparison.Ordinal);
            var document = XDocument.Load(path);
            if (document.Descendants("SunderPackageReference").Any())
                Assert.Single(document.Descendants("Import"), import => import.Attribute("Sdk")?.Value == "Sunder.Package.Build"
                    && import.Attribute("Project")?.Value == "TestReferences.targets");
            foreach (var reference in document.Descendants().Where(value => value.Name.LocalName is "ProjectReference" or "SunderPackageReference"))
            {
                if (reference.Attribute("Include") is not { } pathAttribute) continue;
                var include = pathAttribute.Value.Replace('\\', '/');
                if (include.Contains("$(", StringComparison.Ordinal)) continue;
                var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, include));
                Assert.True(File.Exists(target), $"Missing project reference: {target}");
                var relative = Path.GetRelativePath(root, target).Replace('\\', '/');
                var package = CurrentContractInventory.Packages.SingleOrDefault(value => value.ProjectPath == relative);
                if (reference.Name == "SunderPackageReference")
                {
                    Assert.NotNull(package);
                    Assert.Contains(reference.Attribute("Role")?.Value, package.HasApp ? new[] { "worker", "app" } : ["worker"]);
                }
                else if (package is not null)
                {
                    Assert.Equal("GetSunderPackageRoleInputs", reference.Attribute("Targets")?.Value);
                    Assert.Equal("false", reference.Attribute("ReferenceOutputAssembly")?.Value);
                    Assert.Equal("SunderPackageReferenceRole=worker", reference.Attribute("AdditionalProperties")?.Value);
                }
            }
        }
        var targets = XDocument.Load(Path.Combine(root, "Directory.Build.targets"));
        foreach (var name in new[] { "SunderContractBundle", "SunderUsesContract", "SunderRpcProvider", "SunderRpcBinding", "SunderPackageAppProject", "SunderPackagePrimaryProject" })
            Assert.Empty(targets.Descendants(name));
        Assert.Equal("buildTransitive", Assert.Single(targets.Descendants("PackageReference"), value => value.Attribute("Include")?.Value == "Sunder.Sdk.Stacks").Attribute("ExcludeAssets")?.Value);
    }

    private static IEnumerable<string> Removed(IEnumerable<XElement> items) => items
        .SelectMany(item => (item.Attribute("Remove")?.Value ?? "").Replace('\\', '/').Split(';', StringSplitOptions.RemoveEmptyEntries))
        .Order(StringComparer.Ordinal);

    private static void AssertMakerSourceSelection(XDocument project, string[] common)
    {
        Assert.Equal("true", Assert.Single(project.Descendants("SunderPackageBrowserCompile")).Value);
        var groups = project.Descendants("ItemGroup").Where(g => g.Attribute("Condition") is not null).ToArray();
        var browser = Assert.Single(groups, g => g.Attribute("Condition")!.Value == "'$(SunderBrowserApp)' == 'true'");
        var native = Assert.Single(groups, g => g.Attribute("Condition")!.Value == "'$(SunderBrowserApp)' != 'true'");
        string[] nativeFiles =
        [
            "../Sunder.Package.Agent.Shared/Presentation/PresentationOperationObserver.cs", "App/**/*.cs",
            "BuilderDevelopmentSession.cs", "BuilderJobExecution.cs", "BuilderJobJournal*.cs", "BuilderOperationQueue.cs",
            "BuilderPackageOperations*.cs", "BuilderPathService.cs", "BuilderProjectApplicationService.cs",
            "BuilderProjectPersistence.cs", "BuilderProjectStore.cs", "BuilderProjectViewModel*.cs", "BuilderReloadProgress.cs",
            "BuilderSettingsViewModel.cs", "BuilderUiDispatcher.cs", "BuilderViewModel*.cs",
        ];
        Assert.Equal(nativeFiles.Order(StringComparer.Ordinal), Removed(browser.Elements("Compile")));
        Assert.Equal(["Paired/**/*.cs"], Removed(native.Elements("Compile")));
        Assert.Equal(["App/**/*.axaml"], Removed(browser.Elements("AvaloniaXaml")));
        Assert.Equal(["Paired/**/*.axaml"], Removed(native.Elements("AvaloniaXaml")));
        Assert.Equal(common.Order(StringComparer.Ordinal),
            Removed(project.Descendants("Compile").Where(item => item.Parent != native && item.Parent != browser)));
        Assert.Equal(["App/**/*.axaml", "Paired/**/*.axaml"], Removed(project.Descendants("AvaloniaXaml")));
        Assert.All(project.Descendants().Where(item => item.Attribute("Remove") != null), item => Assert.Null(item.Attribute("Condition")));
    }

    [Theory]
    [InlineData("younics.ai.agent.owner.runtime", 30)]
    [InlineData("younics.ai.agent.tools.shell.commands", 3)]
    [InlineData("younics.ai.agent.memory.semantic.inspector", 16)]
    [InlineData("younics.ai.agent.subagents.owner", 16)]
    [InlineData("younics.sunder.package.maker.runtime", 2)]
    public void PairedViews_UseOnlyReviewedOwnerMethods(string contractId, int count)
    {
        var contract = CurrentContractInventory.Find(contractId);
        Assert.Equal("package", contract.Exposure);
        Assert.True(contract.App);
        var package = CurrentContractInventory.Owner(contract.PackageId);
        var project = XDocument.Load(Path.Combine(RegressionTestRpcDescriptors.RepositoryRoot, package.ProjectPath));
        var selected = project.Descendants("SunderBrowserRpcMethod").Select(item => item.Attribute("Include")!.Value).ToArray();
        var expected = contract.Methods.Where(method => package.Key == "agent-builder"
                ? method is "paired-projects" or "request-build" : method != "memories")
            .Select(method => $"{contractId}:{contract.Service}:{method}");
        if (contractId == "younics.ai.agent.owner.runtime")
        {
            var profiles = CurrentContractInventory.Find("younics.ai.agent.agent.profile");
            Assert.True(profiles.App && profiles.Exposure == "package" && profiles.PackageId == contract.PackageId);
            string[] methods = ["create-workspace-profile", "invalidate-workspace-selection", "list-workspace-profiles"];
            Assert.All(methods, method => Assert.Contains(method, profiles.Methods));
            expected = expected.Concat(methods.Select(method => $"younics.ai.agent.agent.profile:{profiles.Service}:{method}"));
        }
        Assert.Equal(count, selected.Length);
        Assert.Equal(expected.Order(StringComparer.Ordinal), selected);
        Assert.Empty(project.Descendants("SunderBrowserSetting"));
    }

    [Fact]
    public void PairedViewLinks_SelectOnlyProfileAndTranscriptDestinations()
    {
        const string owner = "younics.ai.agent";
        const string chat = $"{owner}:{owner}.chat";
        const string history = $"{owner}:{owner}.history";
        const string sessions = $"{owner}.subagents:{owner}.subagents.sessions";
        const string anchor = "workspaceId,sessionId,turnId,itemId,callId,anchorKind,createdAtUtc";
        foreach (var package in CurrentContractInventory.Packages)
        {
            var project = XDocument.Load(Path.Combine(RegressionTestRpcDescriptors.RepositoryRoot, package.ProjectPath));
            string[] expected = package.Key switch
            {
                "agent" =>
                [
                    $"{chat}:{owner}:{owner}.profiles:profileId", $"{chat}:{sessions}:{anchor}",
                    $"{history}:{chat}:{anchor}", $"{history}:{sessions}:{anchor}",
                ],
                "agent-subagents" => [$"{chat}:{sessions}:{anchor}", $"{history}:{sessions}:{anchor}"],
                _ => [],
            };
            Assert.Equal(expected, project.Descendants("SunderBrowserViewLink").Select(item => item.Attribute("Include")!.Value));
        }
    }

    [Fact]
    public void PairedStacks_SelectOnlyReviewedRuntimeContributors()
    {
        foreach (var package in CurrentContractInventory.Packages)
        {
            var project = XDocument.Load(Path.Combine(RegressionTestRpcDescriptors.RepositoryRoot, package.ProjectPath));
            string[] expected = package.Key switch
            {
                "agent-execution-docker" => ["docker.stack"],
                "agent-subagents" => ["subagents.stack"],
                _ => [],
            };
            Assert.Equal(expected, project.Descendants("SunderBrowserStackProvider").Select(item => item.Attribute("Include")!.Value));
        }
    }

    [Fact]
    public void CurrentOutputs_MatchReviewedContractsProvidersPoliciesAuthoritiesAndCapabilities()
    {
        var root = RegressionTestRpcDescriptors.RepositoryRoot;
        Assert.Equal(35, CanonicalDescriptorInventory.Read().Count);
        using var inventory = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "packages.json")));
        foreach (var package in AgentPackageRepositoryInventory.GetRuntimePackageProjects())
        {
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(package.ManifestPath));
            CurrentPackagePolicyAssertions.AssertManifest(manifest.RootElement,
                path => File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(package.ManifestPath)!, "../payload/shared", path)),
                inventory.RootElement, useCheckedInSelection: true);
        }
    }
}
