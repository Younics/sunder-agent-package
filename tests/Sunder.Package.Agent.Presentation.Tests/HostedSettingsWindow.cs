using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using Sunder.App.Bridge;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia;
using Sunder.Sdk.Avalonia.Hosting;

namespace Sunder.Package.Agent.Presentation.Tests;

// Exercise the real host boundary as well as the package's own scrolling content.
internal sealed class HostedSettingsWindow : IAsyncDisposable
{
    private readonly Control? _view;
    private readonly AppPackageViewRegistry _registry = new();
    private IAppPackageActivationV1? _activation;
    private readonly PackageViewHostService _host;
    internal SettingsWindowViewModel Model { get; }
    internal SettingsWindow Window { get; }
    internal const string PackageId = "local.hosted.settings";

    internal HostedSettingsWindow(Control? view, string root, IReadOnlyList<PackageSettingsSchemaDescriptor>? schemas = null)
    {
        _view = view;
        _host = new(_registry, [], [], [], sessionFolder: null);
        Model = new(new EmptySettingsClient(schemas ?? []), _host, new CliInstallationService(),
            runtimeResourcePolicySettingsService: new AppRuntimeResourcePolicySettingsService(Path.Combine(root, "ui-resource-policy.json")));
        Window = new() { DataContext = Model, MinWidth = 0, Width = 1294, Height = 800 };
        Window.Styles.Add(new StyleInclude(new Uri("avares://Sunder.App/"))
            { Source = new Uri("avares://Sunder.App/Styles/SunderShellStyles.axaml") });
    }

    internal async Task ShowAsync()
    {
        if (_view is not null)
            _activation = await AppPackageRuntime.CreateAsync(new SettingsModule(_view),
                DispatchProxy.Create<IAppPackageHostV1, LayoutHost>(), new AppPackageContributionRegistry(_registry, PackageId));
        await Model.RefreshPackageSectionsAsync();
        Xunit.Assert.True(await Model.SelectPackageSettingsAsync(PackageId));
        Window.Show();
        Window.UpdateLayout();
    }

    public async ValueTask DisposeAsync()
    {
        Window.CloseForShutdown();
        Model.Dispose();
        // The fixture registers the view directly, without installing a package
        // handle for the host to retire. Drain that registration before its DI.
        var release = await _registry.UnregisterPackageWithOutcomeAsync(PackageId, CancellationToken.None);
        await _host.DisposeAsync();
        if (_activation is not null) await _activation.DisposeAsync();
        Xunit.Assert.True(release.CleanupProven);
        Xunit.Assert.Null(_view?.DataContext);
    }

    private sealed class SettingsModule(Control view) : ISunderAppPackageModule
    {
        public void ConfigureAppServices(IServiceCollection services, IPackageContext context) => services.AddSingleton(view);
        public void RegisterAppContributions(ISunderAppContributionRegistry registry, IServiceProvider services)
            => ((IAvaloniaPackageContributionRegistry)registry).RegisterSettingsView<Control>();
    }

    public class LayoutHost : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => throw new NotSupportedException("The layout fixture cannot invoke host services: " + method?.Name);
    }

    private sealed class EmptySettingsClient(IReadOnlyList<PackageSettingsSchemaDescriptor> schemas) : IRuntimePackageSettingsClient
    {
        public Task<IReadOnlyList<PackageSettingsSchemaDescriptor>> GetPackageSettingsSchemasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(schemas);
        public Task<PackageSettingsValuesResponse?> GetPackageSettingsValuesAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult<PackageSettingsValuesResponse?>(null);
        public Task SavePackageSettingsValuesAsync(string packageId, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Layout fixtures cannot save settings.");
        public void Dispose() { }
    }
}
