using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Provider.Shared;
using Sunder.Generated.Packages.Younics_Ai_Agent_Provider_Anthropic_Services;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Provider.Anthropic;

public sealed partial class AnthropicSettingsViewModel : ObservableObject,
    IPackageViewNavigationPreparationTarget,
    IDisposable
{
    private readonly ApiKeyUtilitySettingsState _settings;

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } =
        [AnthropicProviderConfiguration.ApiKeySecretKey, AnthropicProviderConfiguration.UtilityModelKey];

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal AnthropicSettingsViewModel(
        IPackageContext packageContext,
        ICredentialSettingsService credentials)
    {
        _settings = new ApiKeyUtilitySettingsState(
            packageContext,
            credentials.GetStatusAsync,
            credentials.SetAsync,
            credentials.ClearAsync,
            "A stored API key is used for Claude chat. Blank input retains the current key.",
            "sk-ant-...",
            static hasCredential => hasCredential
                ? new ApiKeyStatus("Stored", "Anthropic API-key chat is ready.")
                : new ApiKeyStatus("Not stored", "Add an API key to enable Claude chat.", IsWarning: true),
            AnthropicProviderConfiguration.UtilityModelSelection);
    }

    internal ApiKeySettingsState ApiKeySettings => _settings.ApiKey;

    internal UtilityModelSettingsState UtilityModelSettings => _settings.UtilityModel;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => _settings.InitializeAsync(cancellationToken);

    public async ValueTask<bool> PrepareNavigationAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return true;
    }

    public ValueTask OnNavigationPresentedAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    [RelayCommand]
    private Task SaveSettingsAsync() => _settings.SaveAsync();

    public void Dispose() => _settings.Dispose();
}
