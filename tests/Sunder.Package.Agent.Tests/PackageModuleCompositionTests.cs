using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Notifications;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class PackageModuleCompositionTests
{
    private static readonly IReadOnlyDictionary<string, string[]> ExpectedRegistrations =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Sunder.Package.Agent"] =
            [
                PackageView("younics.ai.agent.chat", "Sunder.Package.Agent.PackageViews.AgentChatView"),
                PackageView("younics.ai.agent.history", "Sunder.Package.Agent.PackageViews.AgentHistorySearchView"),
                PackageView("younics.ai.agent.workspaces", "Sunder.Package.Agent.PackageViews.AgentWorkspacesView"),
                PackageView("younics.ai.agent.profiles", "Sunder.Package.Agent.PackageViews.AgentProfilesView"),
                SettingsView("Sunder.Package.Agent.PackageViews.AgentPermissionsView"),
            ],
            ["Sunder.Package.Agent.Builder"] =
            [
                PackageView("younics.sunder.package.maker.projects", "Sunder.Package.Agent.Builder.BuilderView"),
                SettingsView("Sunder.Package.Agent.Builder.BuilderSettingsView"),
            ],
            ["Sunder.Package.Agent.Execution.Docker"] =
            [
                SettingsView("Sunder.Package.Agent.Execution.Docker.DockerExecutionSettingsView"),
            ],
            ["Sunder.Package.Agent.Execution.Local"] =
            [
                SettingsView("Sunder.Package.Agent.Execution.Local.LocalExecutionSettingsView"),
            ],
            ["Sunder.Package.Agent.Mcp"] =
            [
                SettingsView("Sunder.Package.Agent.Mcp.AgentMcpSettingsView"),
            ],
            ["Sunder.Package.Agent.Memory.Semantic"] =
            [
                PackageView("younics.ai.agent.memory.semantic.inspector", "Sunder.Package.Agent.Memory.Semantic.PackageViews.MemoryInspectorView"),
            ],
            ["Sunder.Package.Agent.Provider.Anthropic"] =
            [
                SettingsView("Sunder.Package.Agent.Provider.Anthropic.AnthropicSettingsView"),
            ],
            ["Sunder.Package.Agent.Provider.Gemini"] =
            [
                SettingsView("Sunder.Package.Agent.Provider.Gemini.GeminiSettingsView"),
            ],
            ["Sunder.Package.Agent.Provider.LMStudio"] =
            [
                SettingsView("Sunder.Package.Agent.Provider.LMStudio.LMStudioSettingsView"),
            ],
            ["Sunder.Package.Agent.Provider.OpenAI"] =
            [
                SettingsView("Sunder.Package.Agent.Provider.OpenAI.OpenAiSettingsView"),
            ],
            ["Sunder.Package.Agent.Skills"] =
            [
                SettingsView("Sunder.Package.Agent.Skills.PackageViews.SkillSettingsView"),
            ],
            ["Sunder.Package.Agent.Subagents"] =
            [
                PackageView("younics.ai.agent.subagents.sessions", "Sunder.Package.Agent.Subagents.PackageViews.SubsessionsView"),
                PackageView("younics.ai.agent.subagents.profiles", "Sunder.Package.Agent.Subagents.PackageViews.SubagentsView"),
            ],
            ["Sunder.Package.Agent.Tools.Browser"] =
            [
                PackageView("younics.ai.agent.tools.browser.tabs", "Sunder.Package.Agent.Tools.Browser.BrowserView"),
            ],
            ["Sunder.Package.Agent.Tools.Shell"] =
            [
                PackageView("younics.ai.agent.tools.shell.commands", "Sunder.Package.Agent.Tools.Shell.CommandsView"),
            ],
        };

    public static IEnumerable<object[]> AppPackageNames
        => AgentPackageRepositoryInventory.GetRuntimePackageProjects()
            .Where(static package => package.HasAppRole)
            .Select(static package => new object[] { package.Name });

    [Theory]
    [MemberData(nameof(AppPackageNames))]
    [Trait("Lane", "PackageCompatibility")]
    public async Task AppPackageModule_ConfiguresValidatedServicesAndRegistersContributions(string packageName)
    {
        using var roles = new CanonicalPackageRoles();
        using var packageScope = RegressionTestPackageScope.Create();
        using var rpcState = new RegressionTestRpcState();
        using var extensionCatalog = new RegressionTestExtensionCatalog();
        var services = new ServiceCollection();
        services.AddSingleton<IPackageContext>(packageScope.Context);
        services.AddSingleton<Sunder.Sdk.Rpc.ISunderRpcClient>(
            new RegressionTestRpcClient(rpcState, packageName));
        services.AddSingleton<IBackgroundTaskQueue, CompositionBackgroundTaskQueue>();
        services.AddSingleton<IPackageNotificationService>(NullPackageNotificationService.Instance);
        services.AddSingleton<IPackageSettingsNavigationService>(NullPackageSettingsNavigationService.Instance);
        services.AddSingleton<IPackageShellViewService>(new CapturingHistoryShellViewService());
        services.AddSingleton<IPackageNativeBrowser>(_ => throw new InvalidOperationException("Composition must not open a browser."));
        services.AddSingleton<IPackageSystemPermissions>(_ => throw new InvalidOperationException("Composition must not request access."));
        services.AddSingleton<IPackageDevelopmentService>(new CompositionDevelopmentHost());
        services.AddSingleton<IPackageLogNavigationService>(new CompositionDevelopmentHost());
        services.AddSingleton<IPackageAppStateUpdates, BuilderUiStateUpdates>();
        services.AddSingleton<IPackageWorkerExecutionObservations, CompositionWorkerExecutionObservations>();

        var package = GetPackage(packageName);
        var appModule = CreateAppPackageModule(roles, package);
        appModule.ConfigureAppServices(services, packageScope.Context);

        await using var serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
        var registry = new RecordingPackageContributionRegistry();

        appModule.RegisterAppContributions(registry, serviceProvider);

        Assert.Equal(
            ExpectedRegistrations[packageName].Order(StringComparer.Ordinal),
            registry.Registrations.Order(StringComparer.Ordinal));
        if (registry.PackageViews.Count > 0)
        {
            // Compare the published spelling even when the local filesystem ignores case.
            var indexPath = Path.Combine(Path.GetDirectoryName(package.ManifestPath)!, "content-index.json");
            using var index = JsonDocument.Parse(File.ReadAllBytes(indexPath));
            var paths = index.RootElement.GetProperty("files").EnumerateArray()
                .Select(file => file.GetProperty("path").GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.All(registry.PackageViews, view => Assert.Contains($"payload/shared/{view.IconAssetPath}", paths));
        }
        if (packageName == "Sunder.Package.Agent.Builder")
        {
            var modelType = appModule.GetType().Assembly.GetType("Sunder.Package.Agent.Builder.BuilderViewModel", true)!;
            var model = serviceProvider.GetRequiredService(modelType);
            Assert.Same(model, serviceProvider.GetRequiredService(modelType));
        }
    }

    [Theory]
    [MemberData(nameof(AppPackageNames))]
    public void AppPackageModule_DoesNotRegisterHostOwnedPackageContext(string packageName)
    {
        using var roles = new CanonicalPackageRoles();
        using var packageScope = RegressionTestPackageScope.Create();
        var services = new ServiceCollection();

        CreateAppPackageModule(roles, GetPackage(packageName)).ConfigureAppServices(services, packageScope.Context);

        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType == typeof(IPackageContext));
    }

    [Fact]
    public void ExactContributionBaseline_CoversEveryRuntimePackage()
    {
        Assert.Equal(
            AgentPackageRepositoryInventory.GetRuntimePackageProjects()
                .Where(static package => package.HasAppRole)
                .Select(static package => package.Name),
            ExpectedRegistrations.Keys.Order(StringComparer.Ordinal));
    }

    private static RuntimePackageProject GetPackage(string packageName)
        => Assert.Single(
            AgentPackageRepositoryInventory.GetRuntimePackageProjects(),
            package => string.Equals(package.Name, packageName, StringComparison.Ordinal));

    private static ISunderAppPackageModule CreateAppPackageModule(CanonicalPackageRoles roles, RuntimePackageProject package)
    {
        Assert.NotNull(package.AppAssemblyName);
        var assembly = roles.Load(package, "app");
        var appTypes = assembly.GetTypes()
            .Where(static type => !type.IsAbstract && typeof(ISunderAppPackageModule).IsAssignableFrom(type))
            .ToArray();

        var appType = Assert.Single(appTypes);
        return Assert.IsAssignableFrom<ISunderAppPackageModule>(Activator.CreateInstance(appType));
    }

    private static string PackageView(string id, string implementationType)
        => $"package-view:{id}:{implementationType}";

    private static string SettingsView(string implementationType)
        => $"settings-view:{implementationType}";

    private sealed class CompositionWorkerExecutionObservations : IPackageWorkerExecutionObservations
    {
        public Task<PackageWorkerExecutionReference> CaptureAsync<TService>(
            Sunder.Sdk.Services.ServiceProvider<TService> provider, CancellationToken cancellationToken = default) where TService : class
            => throw new InvalidOperationException("Composition must not capture a worker execution.");

        public Task<PackageWorkerExecutionObservation> ObserveAsync(PackageWorkerExecutionReference reference,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Composition must not observe worker cleanup.");
    }

}
