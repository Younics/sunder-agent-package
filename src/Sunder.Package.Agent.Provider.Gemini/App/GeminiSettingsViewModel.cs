using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Provider.Shared;
using Sunder.Generated.Packages.Younics_Ai_Agent_Provider_Gemini_Services;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Provider.Gemini;

public sealed partial class GeminiSettingsViewModel : ObservableObject,
    IPackageViewNavigationPreparationTarget,
    IDisposable
{
    private readonly ApiKeyUtilitySettingsState _settings;

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } =
        [GeminiProviderConfiguration.ApiKeySecretKey, GeminiProviderConfiguration.UtilityModelKey];

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal GeminiSettingsViewModel(
        IPackageContext packageContext,
        ICredentialSettingsService credentials)
    {
        _settings = new ApiKeyUtilitySettingsState(
            packageContext,
            credentials.GetStatusAsync,
            credentials.SetAsync,
            credentials.ClearAsync,
            "A stored API key enables Gemini chat and embeddings. Blank input retains the current key.",
            "AIza...",
            static hasCredential => hasCredential
                ? new ApiKeyStatus("Stored", "Gemini API-key chat and embeddings are ready.")
                : new ApiKeyStatus("Not stored", "Add an API key to enable Gemini chat and embeddings.", IsWarning: true),
            GeminiProviderConfiguration.UtilityModelSelection);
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
