using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Sunder.Package.Agent.Provider.OpenAI.Tests;

// Cross-provider source and generated-role assertions belong to the family lane.
public sealed partial class ProviderArchitectureTests
{
    [Fact]
    public void ProviderSharedSource_DeclaresNoPublicTypes()
    {
        var sharedDirectory = Path.Combine(GetRepositoryRoot(), "src", "Sunder.Package.Agent.Provider.Shared");
        var violations = Directory.EnumerateFiles(sharedDirectory, "*.cs", SearchOption.TopDirectoryOnly)
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (path, line, lineNumber: index + 1)))
            .Where(item => PublicTypeDeclaration().IsMatch(item.line))
            .Select(item => $"{Path.GetFileName(item.path)}:{item.lineNumber}: {item.line.Trim()}")
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void ProviderPackages_LinkTheSharedProviderSources()
    {
        var sourceDirectory = Path.Combine(GetRepositoryRoot(), "src");
        const string prefix = "Sunder.Package.Agent.Provider.";
        const string shared = "../Sunder.Package.Agent.Provider.Shared/";
        string[] common =
        [
            "ApiKeySettingsState.cs", "UtilityModelSettingsState.cs",
            "ProviderChatResponseAggregator.cs", "ProviderChatStream.cs", "ProviderChatValues.cs",
            "ProviderContextWindowFailureClassifier.cs", "ProviderCredentialAccessor.cs",
            "ProviderErrorDiagnosticExtractor.cs", "ProviderJson.cs", "ProviderModelCatalog.cs",
            "ProviderModelId.cs", "ProviderModelReasoning.cs", "ProviderResponseUpdates.cs",
            "ProviderStreamTelemetry.cs", "ProviderToolResult.cs", "ProviderUtilityModelSelection.cs",
        ];
        var extras = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Anthropic"] = ["ApiKeyUtilitySettingsState.cs", "ProviderConfigurationSections.cs", "ProviderRetryMetadata.cs"],
            ["Gemini"] = ["ApiKeyUtilitySettingsState.cs", "ProviderConfigurationSections.cs", "ProviderEmbeddingBatch.cs", "ProviderRetryMetadata.cs"],
            ["LMStudio"] = ["ProviderConfigurationSections.cs", "ProviderEmbeddingBatch.cs"],
            ["OpenAI"] = ["ProviderEmbeddingBatch.cs", "ProviderRetryMetadata.cs"],
        };
        var providers = Directory.EnumerateDirectories(sourceDirectory, prefix + "*")
            .Select(path => Path.GetFileName(path)[prefix.Length..])
            .Where(name => name != "Shared");
        Assert.Equal(extras.Keys.Order(StringComparer.Ordinal), providers.Order(StringComparer.Ordinal));

        // The plan records the evaluated inputs, including imports and exclusions.
        foreach (var (provider, optional) in extras)
        {
            using var plan = ReadRolePlan(Path.Combine(sourceDirectory, prefix + provider));
            var actual = plan.RootElement.GetProperty("sourceFiles").EnumerateArray()
                .Select(source => source.GetProperty("path").GetString()!.Replace('\\', '/'))
                .Where(path => path.StartsWith(shared, StringComparison.OrdinalIgnoreCase))
                .Select(path => path[shared.Length..]);
            Assert.Equal(common.Concat(optional).Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        }
    }

    private static JsonDocument ReadRolePlan(string projectRoot)
    {
        var configuration = typeof(ProviderArchitectureTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        return JsonDocument.Parse(File.ReadAllBytes(Path.Combine(projectRoot, "obj", configuration,
            "net11.0/sunder-analysis", RuntimeInformation.RuntimeIdentifier, "sunder-rpc/package-role-plan.v1.json")));
    }

    [Fact]
    public void ProviderApps_GeneratedRolePlansUseExactSharedSourceAllowlists()
    {
        var repositoryRoot = GetRepositoryRoot();
        var agentSharedRoot = Path.GetFullPath(Path.Combine(
            repositoryRoot,
            "src",
            "Sunder.Package.Agent.Shared"));
        var agentSharedPrefix = agentSharedRoot.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var expectedByProvider = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["Anthropic"] = ProviderSettingsSharedSources,
            ["Gemini"] = ProviderSettingsSharedSources,
            ["LMStudio"] = ProviderSettingsSharedSources,
            ["OpenAI"] = ProviderSettingsSharedSources.Concat(
                [
                    "Presentation/PackageCallbackFlowRunner.cs",
                    "Presentation/PresentationOperationObserver.cs",
                    "Presentation/PresentationTaskScope.cs",
                ])
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
        };

        foreach (var provider in expectedByProvider)
        {
            var projectPath = Path.Combine(
                repositoryRoot,
                "src",
                $"Sunder.Package.Agent.Provider.{provider.Key}",
                $"Sunder.Package.Agent.Provider.{provider.Key}.csproj");
            var project = XDocument.Load(projectPath);
            var broadCompileIncludes = project.Descendants("Compile")
                .Select(static element => element.Attribute("Include")?.Value)
                .Where(static include => include is not null
                                         && include.Contains("Sunder.Package.Agent.Shared", StringComparison.OrdinalIgnoreCase)
                                         && include.Contains('*'))
                .ToArray();

            Assert.Empty(broadCompileIncludes);

            var projectRoot = Path.GetDirectoryName(projectPath)!;
            using var plan = ReadRolePlan(projectRoot);
            Assert.True(plan.RootElement.GetProperty("hasApp").GetBoolean());
            var appCompile = plan.RootElement.GetProperty("appCompile").EnumerateArray().Select(item => item.GetProperty("path").GetString()!).ToArray();
            Assert.NotEmpty(appCompile);
            var duplicatePaths = appCompile
                .GroupBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .Where(static group => group.Count() > 1)
                .Select(static group => group.Key)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Assert.True(
                duplicatePaths.Length == 0,
                $"{provider.Key} App links duplicate Compile sources: [{string.Join(", ", duplicatePaths)}].");

            var actualSharedSources = plan.RootElement.GetProperty("types").EnumerateArray()
                .Where(type => type.GetProperty("roles").GetString() is "app" or "shared")
                .SelectMany(type => type.GetProperty("sources").EnumerateArray())
                .Select(source => Path.GetFullPath(source.GetString()!, projectRoot))
                .Where(path => path.StartsWith(agentSharedPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(path => Path.GetRelativePath(agentSharedRoot, path).Replace('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.True(
                provider.Value.SetEquals(actualSharedSources),
                $"{provider.Key} App shared Compile sources were [{string.Join(", ", actualSharedSources.Order(StringComparer.OrdinalIgnoreCase))}].");
        }
    }

    [Fact]
    public void BrowserSettings_OnlySelectOwnerOperationsAndNonSecretModelOrBillingKeys()
    {
        foreach (var provider in new[] { "Anthropic", "Gemini", "LMStudio", "OpenAI" })
        {
            var name = $"Sunder.Package.Agent.Provider.{provider}";
            var project = XDocument.Load(Path.Combine(GetRepositoryRoot(), "src", name, name + ".csproj"));
            var package = "younics.ai.agent.provider." + provider.ToLowerInvariant();
            var prefix = provider == "OpenAI" ? ".management:management:" : ".credentials:credential-settings:";
            string[] allowed = provider switch
            {
                "OpenAI" => ["clear-credential", "disconnect-auth", "get-auth-status", "get-credential-status",
                    "get-saved-auth-status", "rename-account", "select-account", "set-credential"],
                "LMStudio" => ["clear", "get-endpoint", "get-status", "set"],
                _ => ["clear", "get-status", "set"],
            };
            string[] fields = provider == "OpenAI" ? ["auth.mode", "utility.modelId"] : ["utility.modelId"];
            Assert.Equal(allowed.Select(method => package + prefix + method), Includes("SunderBrowserRpcMethod"));
            Assert.Equal(fields, Includes("SunderBrowserSetting"));

            IEnumerable<string> Includes(string item) => project.Descendants(item)
                .Select(element => element.Attribute("Include")!.Value).Order(StringComparer.Ordinal);
        }
    }

    [Fact]
    public void ProviderSettingsViewModels_DoNotAccessRuntimeSecretsDirectly()
    {
        var sourceDirectory = Path.Combine(GetRepositoryRoot(), "src");
        var settingsViewModels = Directory.EnumerateDirectories(sourceDirectory, "Sunder.Package.Agent.Provider.*")
            .Where(path => !path.EndsWith(".Shared", StringComparison.Ordinal))
            .SelectMany(path => Directory.EnumerateFiles(path, "*SettingsViewModel.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(4, settingsViewModels.Length);
        foreach (var path in settingsViewModels)
        {
            var source = File.ReadAllText(path);
            Assert.DoesNotContain("ProviderCredentialAccessor", source, StringComparison.Ordinal);
            Assert.DoesNotContain(".Secrets", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProviderAssemblies_PublicTypesStayWithinTheApprovedArchitectureSurface()
    {
        var expectedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Anthropic.AnthropicAgentProvider",
            "Anthropic.AnthropicProviderConfiguration",
            "Anthropic.AnthropicSettingsView",
            "Anthropic.AnthropicSettingsViewModel",
            "Gemini.GeminiAgentProvider",
            "Gemini.GeminiEmbeddingProvider",
            "Gemini.GeminiProviderConfiguration",
            "Gemini.GeminiSettingsView",
            "Gemini.GeminiSettingsViewModel",
            "LMStudio.LMStudioAgentProvider",
            "LMStudio.LMStudioEmbeddingProvider",
            "LMStudio.LMStudioProviderConfiguration",
            "LMStudio.LMStudioSettingsLoadState",
            "LMStudio.LMStudioSettingsView",
            "LMStudio.LMStudioSettingsViewModel",
            "OpenAI.ApiKeyAuthStrategy",
            "OpenAI.CodexConnectedAuthStrategy",
            "OpenAI.CodexConnectedTransport",
            "OpenAI.CodexResponseContinuationStore",
            "OpenAI.OpenAiAgentProvider",
            "OpenAI.OpenAiSettingsAccount",
            "OpenAI.OpenAiChatGptAccountOption",
            "OpenAI.OpenAiCodexSession",
            "OpenAI.OpenAiEmbeddingProvider",
            "OpenAI.OpenAiPackageAuthHandler",
            "OpenAI.OpenAiProviderConfiguration",
            "OpenAI.OpenAiSettingsView",
            "OpenAI.OpenAiSettingsViewModel",
        };
        var providerRoot = Path.Combine(GetRepositoryRoot(), "src");
        var actualTypes = Directory.EnumerateDirectories(providerRoot, "Sunder.Package.Agent.Provider.*")
            .Where(path => !path.EndsWith(".Shared", StringComparison.Ordinal))
            .SelectMany(path => Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories)
                .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                               && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .SelectMany(file => File.ReadLines(file)
                    .Select(line => PublicTypeName().Match(line))
                    .Where(match => match.Success)
                    .Select(match => $"{Path.GetFileName(path)["Sunder.Package.Agent.Provider.".Length..]}.{match.Groups[1].Value}")))
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(
            expectedTypes.SetEquals(actualTypes),
            $"Provider public type surface changed. Actual: [{string.Join(", ", actualTypes.Order())}]. "
            + "Update this architecture allowlist deliberately; it is not a binary API compatibility baseline.");
    }

    [Fact]
    public void VendorTestProjects_ReferenceOnlyTheirCanonicalRolesAndTestSupport()
    {
        var testsDirectory = Path.Combine(GetRepositoryRoot(), "tests");
        var testProjects = Directory.EnumerateDirectories(testsDirectory, "Sunder.Package.Agent.Provider.*.Tests")
            .SelectMany(path => Directory.EnumerateFiles(path, "*.csproj", SearchOption.TopDirectoryOnly))
            .ToArray();

        Assert.NotEmpty(testProjects);
        foreach (var projectPath in testProjects)
        {
            var projectName = Path.GetFileNameWithoutExtension(projectPath);
            var vendor = projectName["Sunder.Package.Agent.Provider.".Length..^".Tests".Length];
            var expectedReferences = new HashSet<string>(StringComparer.Ordinal)
            {
                $"Sunder.Package.Agent.Provider.{vendor}",
                "Sunder.Package.Agent.Provider.TestSupport",
                "Sunder.Package.Agent.TestSupport",
                "Sunder.Package.Agent.TestSupport.Avalonia",
            };
            var references = XDocument.Load(projectPath).Descendants()
                .Where(reference => reference.Name.LocalName is "ProjectReference" or "SunderPackageReference").ToArray();
            var actualReferences = references
                .Select(element => (string)element.Attribute("Include")!)
                .Select(include => include.Replace('\\', Path.DirectorySeparatorChar))
                .Select(path => Path.GetFileNameWithoutExtension(path)!)
                .ToHashSet(StringComparer.Ordinal);

            Assert.True(
                expectedReferences.SetEquals(actualReferences),
                $"{projectName} references [{string.Join(", ", actualReferences.Order())}].");
            var roles = references.Where(reference => ((string)reference.Attribute("Include")!)
                .Replace('\\', '/').EndsWith($"/Sunder.Package.Agent.Provider.{vendor}.csproj", StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, roles.Length);
            Assert.All(roles, role => Assert.Equal("SunderPackageReference", role.Name.LocalName));
            var worker = Assert.Single(roles, role => (string?)role.Attribute("Role") == "worker");
            var app = Assert.Single(roles, role => (string?)role.Attribute("Role") == "app");
            Assert.Contains("global", ((string)worker.Attribute("Aliases")!).Split(','));
            Assert.DoesNotContain("global", ((string)app.Attribute("Aliases")!).Split(','));
        }
    }

    [Fact]
    public void ProviderPackages_DoNotReimplementSharedResponseAndLifecycleScaffolding()
    {
        var sourceDirectory = Path.Combine(GetRepositoryRoot(), "src");
        var providerFiles = Directory.EnumerateDirectories(sourceDirectory, "Sunder.Package.Agent.Provider.*")
            .Where(path => !path.EndsWith(".Shared", StringComparison.Ordinal))
            .SelectMany(path => Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();
        var forbiddenFragments = new[]
        {
            "new ChatResponseUpdate",
            "new UsageContent",
            "\"provider.request.start\"",
            "\"provider.stream.first_event\"",
            "\"provider.stream.canceled\"",
            "\"provider.stream.failed\"",
        };
        var violations = providerFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (path, line, lineNumber: index + 1)))
            .Where(item => forbiddenFragments.Any(fragment => item.line.Contains(fragment, StringComparison.Ordinal)))
            .Select(item => $"{Path.GetRelativePath(sourceDirectory, item.path)}:{item.lineNumber}: {item.line.Trim()}")
            .ToArray();

        Assert.True(
            violations.Length == 0,
            "Provider response/lifecycle scaffolding belongs in Provider.Shared:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void ProviderSharedSource_UsesCompositionRatherThanAProviderBaseClass()
    {
        var sharedDirectory = Path.Combine(GetRepositoryRoot(), "src", "Sunder.Package.Agent.Provider.Shared");
        var declarations = Directory.EnumerateFiles(sharedDirectory, "*.cs", SearchOption.TopDirectoryOnly)
            .SelectMany(File.ReadLines)
            .Where(line => line.Contains("abstract class", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(declarations);
    }

    private static string GetRepositoryRoot()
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
                if (File.Exists(Path.Combine(directory.FullName, "Sunder.AgentPackage.slnx")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the AI Agent package repository root from SUNDER_AGENT_REPOSITORY_ROOT, the test output, or the working directory.");
    }

    private static readonly IReadOnlySet<string> ProviderSettingsSharedSources = new HashSet<string>(
        [
            "PackageViews/SunderComboBox.cs",
            "Presentation/OperationState.cs",
            "Presentation/PresentationCancellation.cs",
            "Presentation/PresentationDispatcher.cs",
            "Presentation/PresentationExceptionPolicy.cs",
            "Presentation/ResponsiveGrid.cs",
            "Presentation/SectionHeader.cs",
            "Presentation/SectionHelpButton.cs",
            "Presentation/TimedStatusController.cs",
            "Threading/AgentServiceExceptionPolicy.cs",
        ],
        StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\s*public\s+(?:(?:abstract|sealed|static|partial|readonly|ref)\s+)*(?:class|struct|interface|enum|record|delegate)\b")]
    private static partial Regex PublicTypeDeclaration();

    [GeneratedRegex(@"^\s*public\s+(?:(?:abstract|sealed|static|partial|readonly|ref)\s+)*(?:class|struct|interface|enum|record(?:\s+class|\s+struct)?|delegate)\s+([A-Za-z_][A-Za-z0-9_]*)\b")]
    private static partial Regex PublicTypeName();
}
