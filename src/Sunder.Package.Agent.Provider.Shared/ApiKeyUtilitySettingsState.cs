using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Provider.Shared;

internal sealed class ApiKeyUtilitySettingsState : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _initialization;
    private bool _disposed;

    public ApiKeyUtilitySettingsState(
        IPackageContext packageContext,
        Func<CancellationToken, ValueTask<bool>> getStatus,
        Func<string, CancellationToken, ValueTask<bool>> setCredential,
        Func<CancellationToken, ValueTask<bool>> clearCredential,
        string credentialDescription,
        string credentialPlaceholder,
        Func<bool, ApiKeyStatus> resolveCredentialStatus,
        ProviderUtilityModelSelection utilityModelSelection)
    {
        ApiKey = new ApiKeySettingsState(
            getStatus,
            setCredential,
            clearCredential,
            credentialDescription,
            credentialPlaceholder,
            resolveCredentialStatus);
        UtilityModel = new UtilityModelSettingsState(
            packageContext,
            utilityModelSelection.ConfigurationKey,
            utilityModelSelection.DefaultModelId,
            utilityModelSelection.Options.Select(option => (option.Value, option.Label)),
            utilityModelSelection.Normalize);
    }

    public ApiKeySettingsState ApiKey { get; }

    public UtilityModelSettingsState UtilityModel { get; }

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        Task initialization;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            initialization = _initialization ??= LoadAsync(_lifetime.Token);
        }
        return initialization.WaitAsync(cancellationToken);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        await ApiKey.RefreshCredentialStatusAsync(cancellationToken);
        await UtilityModel.InitializeAsync(cancellationToken);
    }

    public async Task SaveAsync()
    {
        await ApiKey.SaveCredentialAsync();
        await UtilityModel.SaveUtilityModelAsync();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _lifetime.Cancel(); }
        finally
        {
            ApiKey.Dispose();
            UtilityModel.Dispose();
            _lifetime.Dispose();
        }
    }
}
