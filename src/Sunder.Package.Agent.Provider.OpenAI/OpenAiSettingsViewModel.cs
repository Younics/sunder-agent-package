using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Generated.Packages.Younics_Ai_Agent_Provider_Openai_Services;
using Sunder.Package.Agent.Provider.Shared;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Callbacks;
using Sunder.Sdk.Notifications;

namespace Sunder.Package.Agent.Provider.OpenAI;

public sealed partial class OpenAiSettingsViewModel : ObservableObject,
    IPackageViewNavigationPreparationTarget,
    IDisposable
{
    private readonly IPackageContext _packageContext;
    private readonly IManagementService _management;
    private readonly PackageCallbackFlowRunner _callbackFlow;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly PresentationOperationObserver _operations;
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly object _initializationSyncRoot = new();
    private Task? _initialization;
    private int _authorizationActive;
    private bool _disposed;
    private long _statusGeneration;
    private long _authModeIntentRevision;
    private string _activeMode = OpenAiAuthMode.CodexConnected;
    private bool _hasLegacySession;

    private static readonly PresentationOperation SaveSettingsOperation = new(
        "openai.save-settings",
        "OpenAI settings could not be saved. Current authentication state was refreshed.");
    private static readonly PresentationOperation SaveAuthModeOperation = new(
        "openai.save-auth-mode",
        "The OpenAI authentication mode could not be saved. Authentication state was refreshed.");
    private static readonly PresentationOperation AuthorizeOperation = new(
        "openai.authorize",
        "OpenAI authorization could not be completed. Authentication state was refreshed.");
    private static readonly PresentationOperation DisconnectOperation = new(
        "openai.disconnect",
        "The OpenAI account could not be disconnected. Authentication state was refreshed.");
    private static readonly PresentationOperation RefreshAuthOperation = new(
        "openai.refresh-auth",
        "OpenAI authentication state could not be refreshed.");

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } =
        [OpenAiAuthMode.ConfigurationKey, OpenAiProviderConfiguration.ApiKeySecretKey, OpenAiProviderConfiguration.UtilityModelKey];

    internal OpenAiSettingsViewModel(
        IPackageContext packageContext,
        IManagementService management)
        : this(
            packageContext,
            management,
            new PackageCallbackFlowRunner(packageContext.Callbacks),
            PresentationOperationObserver.CreateUnreported("OpenAI settings"))
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal OpenAiSettingsViewModel(IPackageContext context, IManagementService management, IPackageNotificationService notifications)
        : this(context, management, new PackageCallbackFlowRunner(context.Callbacks),
            new PresentationOperationObserver(context, notifications, "OpenAI settings")) { }

    internal OpenAiSettingsViewModel(
        IPackageContext packageContext,
        IManagementService management,
        PackageCallbackFlowRunner callbackFlow,
        PresentationOperationObserver operationObserver,
        IPresentationDispatcher? uiDispatcher = null)
    {
        _packageContext = packageContext;
        _management = management;
        _callbackFlow = callbackFlow;
        _operations = operationObserver;
        _uiDispatcher = uiDispatcher ?? PresentationDispatcher.Capture();
        _selectedAuthMode = ResolveAuthModeOption(OpenAiAuthMode.CodexConnected);
        ApiKeySettings = new ApiKeySettingsState(
            management.GetCredentialStatusAsync,
            management.SetCredentialAsync,
            management.ClearCredentialAsync,
            "A stored API key enables embeddings and is used for API-key chat. Blank input retains the current key.",
            "sk-...",
            ResolveApiKeyStatus);
        UtilityModelSettings = new UtilityModelSettingsState(
            packageContext,
            OpenAiProviderConfiguration.UtilityModelSelection.ConfigurationKey,
            OpenAiProviderConfiguration.UtilityModelSelection.DefaultModelId,
            OpenAiProviderConfiguration.UtilityModelSelection.Options.Select(option => (option.Value, option.Label)),
            OpenAiProviderConfiguration.UtilityModelSelection.Normalize);
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Task initialization;
        lock (_initializationSyncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            initialization = _initialization ??= InitializeCoreAsync(_lifetimeCancellation.Token);
        }

        return cancellationToken.CanBeCanceled
            ? initialization.WaitAsync(cancellationToken)
            : initialization;
    }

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

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        var configuredMode = await _packageContext.Settings.GetValueAsync(OpenAiAuthMode.ConfigurationKey, cancellationToken);
        SelectedAuthMode = ResolveAuthModeOption(configuredMode);
        await RefreshStatusCoreAsync(cancellationToken);
    }

    public ObservableCollection<OpenAiAuthModeOption> AuthModes { get; } =
    [
        new(OpenAiAuthMode.CodexConnected, "ChatGPT plan"),
        new(OpenAiAuthMode.ApiKey, "OpenAI API key"),
    ];

    internal ApiKeySettingsState ApiKeySettings { get; }

    internal UtilityModelSettingsState UtilityModelSettings { get; }

    public bool CanSaveAuthMode => !IsBusy;

    public bool CanAuthorize => !_disposed
        && !IsBusy
        && _callbackFlow.IsAvailable
        && SelectedAuthMode?.ModeId == OpenAiAuthMode.CodexConnected;

    public bool CanDisconnectAction => CanDisconnect && !IsBusy;

    public string AuthorizationButtonLabel => IsAuthorizing ? "Waiting for ChatGPT…" : "Continue with ChatGPT";

    public ObservableCollection<OpenAiChatGptAccountOption> ChatGptAccounts { get; } = [];
    [ObservableProperty] private OpenAiChatGptAccountOption? _selectedAccount;
    [ObservableProperty] private string _agentName = "Sunder Agent";
    public bool IsNewRegistration => string.IsNullOrEmpty(SelectedAccount?.ClientId);
    public bool SelectedAccountNeedsConsent => SelectedAccount is { HasSession: true, CanUsePlan: false };
    public bool HasSavedAccounts => ChatGptAccounts.Count > 1;
    public string ActiveBillingLabel => _activeMode == OpenAiAuthMode.ApiKey ? "Active billing: OpenAI API key"
        : IsCodexConnected ? "Active billing: ChatGPT plan" : "ChatGPT plan · authorization required";
    [ObservableProperty] private string? _billingMessage;

    partial void OnSelectedAccountChanged(OpenAiChatGptAccountOption? value)
    {
        OnPropertyChanged(nameof(IsNewRegistration));
        OnPropertyChanged(nameof(SelectedAccountNeedsConsent));
        CanDisconnect = value?.HasSession == true || (_hasLegacySession && IsNewRegistration);
    }

    public bool IsCodexStatusWarning => !IsCodexConnected && !IsCodexStatusError;

    [ObservableProperty]
    private OpenAiAuthModeOption? _selectedAuthMode;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isAuthorizing;

    [ObservableProperty]
    private bool _canDisconnect;

    [ObservableProperty]
    private string _codexStatusLabel = string.Empty;

    [ObservableProperty]
    private string _codexStatusDetail = string.Empty;

    [ObservableProperty]
    private bool _isCodexConnected;

    [ObservableProperty]
    private bool _isCodexStatusError;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSaveAuthMode));
        OnPropertyChanged(nameof(CanAuthorize));
        OnPropertyChanged(nameof(CanDisconnectAction));
        AuthorizeCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsAuthorizingChanged(bool value) => OnPropertyChanged(nameof(AuthorizationButtonLabel));

    partial void OnCanDisconnectChanged(bool value) => OnPropertyChanged(nameof(CanDisconnectAction));

    partial void OnIsCodexConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCodexStatusWarning));
        OnPropertyChanged(nameof(AuthorizationButtonLabel));
        OnPropertyChanged(nameof(ActiveBillingLabel));
    }

    partial void OnIsCodexStatusErrorChanged(bool value) => OnPropertyChanged(nameof(IsCodexStatusWarning));

    partial void OnSelectedAuthModeChanged(OpenAiAuthModeOption? value)
    {
        BillingMessage = null;
        Interlocked.Increment(ref _authModeIntentRevision);
        OnPropertyChanged(nameof(CanAuthorize));
        AuthorizeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task SaveAsync()
        => _operations.RunAsync(
            SaveSettingsOperation,
            SaveCoreAsync,
            ReconcileAuthStatusAsync);

    private async Task SaveCoreAsync(CancellationToken cancellationToken)
    {
        await ApiKeySettings.SaveCredentialAsync();
        await SaveAuthModeValueAsync(SelectedAuthMode?.ModeId ?? OpenAiAuthMode.CodexConnected, cancellationToken);
        await UtilityModelSettings.SaveUtilityModelAsync();
        await RefreshStatusCoreAsync(cancellationToken);
    }

    [RelayCommand]
    private Task SaveAuthModeAsync()
        => _operations.RunAsync(
            SaveAuthModeOperation,
            SaveAuthModeCoreAsync,
            ReconcileAuthStatusAsync);

    private async Task SaveAuthModeCoreAsync(CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        var mode = SelectedAuthMode?.ModeId ?? OpenAiAuthMode.CodexConnected;
        var intentRevision = Volatile.Read(ref _authModeIntentRevision);
        IsBusy = true;
        try
        {
            var changed = await SaveAuthModeValueAsync(mode, cancellationToken);
            if (changed && intentRevision == Volatile.Read(ref _authModeIntentRevision))
            {
                await RefreshStatusCoreAsync(cancellationToken);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAuthorize), AllowConcurrentExecutions = false)]
    private Task AuthorizeAsync(CancellationToken cancellationToken)
        => _operations.RunAsync(
            AuthorizeOperation,
            AuthorizeCoreAsync,
            ReconcileAuthorizationAsync,
            cancellationToken);

    private async Task AuthorizeCoreAsync(CancellationToken cancellationToken)
    {
        if (!CanAuthorize || Interlocked.CompareExchange(ref _authorizationActive, 1, 0) != 0)
        {
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeCancellation.Token);
        Interlocked.Increment(ref _statusGeneration);
        IsBusy = true;
        IsAuthorizing = true;
        IsCodexStatusError = false;
        CodexStatusLabel = "Waiting for authorization";
        CodexStatusDetail = "Complete ChatGPT sign-in in the browser window. Sunder will detect the callback automatically.";
        try
        {
            var parameters = new Dictionary<string, string> { ["sunder.callbackHost"] = "127.0.0.1" };
            if (SelectedAccount?.ClientId is { Length: > 0 } id) parameters["clientId"] = id;
            else parameters["agentName"] = AgentName.Trim();
            try
            {
                await _callbackFlow.RunAsync(
                    PackageCallbackHandlerIds.Authentication,
                    parameters,
                    "OpenAI ChatGPT authorization",
                    lifetime.Token);
            }
            catch (InvalidOperationException exception) when (!PresentationExceptionPolicy.IsFatal(exception))
            {
                throw new PresentationOperationException(
                    "OpenAI authorization did not complete.",
                    exception);
            }
            // Only the Worker's Connected result completes the Host callback. The
            // status of another saved account cannot authorize this billing switch.
            await _packageContext.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.CodexConnected, lifetime.Token);
            SelectedAccount = null;
            await RefreshStatusCoreAsync(lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            if (!_disposed)
            {
                Interlocked.Increment(ref _statusGeneration);
                IsCodexStatusError = true;
                CodexStatusLabel = "Authorization canceled";
                CodexStatusDetail = "Authorization was canceled. Choose Continue with ChatGPT to try again.";
            }
        }
        finally
        {
            Interlocked.Exchange(ref _authorizationActive, 0);
            if (!_disposed)
            {
                IsAuthorizing = false;
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    private Task DisconnectAsync()
        => _operations.RunAsync(
            DisconnectOperation,
            DisconnectCoreAsync,
            ReconcileAuthStatusAsync);

    private async Task DisconnectCoreAsync(CancellationToken cancellationToken)
    {
        if (!CanDisconnectAction) return;
        var selectedClient = IsNewRegistration ? null : SelectedAccount!.ClientId;
        IsBusy = true;
        try
        {
            var result = await _management.DisconnectAuthAsync(selectedClient, cancellationToken);
            await RefreshStatusCoreAsync(cancellationToken);
            if (result.ErrorMessage is { } warning)
            {
                IsCodexStatusError = true;
                CodexStatusDetail = warning;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task RefreshStatusAsync(CancellationToken cancellationToken = default)
        => _operations.RunAsync(
            RefreshAuthOperation,
            RefreshStatusCoreAsync,
            ReconcileAuthStatusAsync,
            cancellationToken);

    private async Task RefreshStatusCoreAsync(CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeCancellation.Token);
        cancellationToken = lifetime.Token;
        var statusGeneration = Interlocked.Increment(ref _statusGeneration);
        var authMode = await OpenAiAuthMode.GetSelectedAsync(_packageContext.Settings, cancellationToken);
        var status = await _management.GetAuthStatusAsync(cancellationToken);
        var utilityModel = await _packageContext.Settings.GetValueAsync(OpenAiProviderConfiguration.UtilityModelKey, cancellationToken);
        var hasCredential = await _management.GetCredentialStatusAsync(cancellationToken);

        if (statusGeneration != Volatile.Read(ref _statusGeneration))
        {
            return;
        }

        _activeMode = authMode;
        OnPropertyChanged(nameof(ActiveBillingLabel));
        var selectedClient = SelectedAccount?.ClientId ?? status.ActiveClientId ?? status.Accounts?.FirstOrDefault()?.ClientId;
        _hasLegacySession = status.ActiveClientId is null && status.HasCachedSession;
        ChatGptAccounts.Clear();
        foreach (var account in status.Accounts ?? []) ChatGptAccounts.Add(account);
        var newAccount = new OpenAiChatGptAccountOption(string.Empty, "Add a ChatGPT account or workspace");
        ChatGptAccounts.Add(newAccount);
        SelectedAccount = ChatGptAccounts.FirstOrDefault(a => a.ClientId == selectedClient) ?? newAccount;
        OnPropertyChanged(nameof(HasSavedAccounts));
        CanDisconnect = SelectedAccount.HasSession || (_hasLegacySession && IsNewRegistration);
        IsCodexConnected = status.IsConnected;
        IsCodexStatusError = status.ErrorMessage is not null || (status.HasCachedSession && !status.IsConnected);
        if (status.IsConnected && authMode == OpenAiAuthMode.CodexConnected)
        {
            CodexStatusLabel = "Connected, active";
            var label = status.Accounts?.FirstOrDefault(a => a.ClientId == status.ActiveClientId)?.Label ?? "Existing Codex connection";
            CodexStatusDetail = $"{label}. Authorized until {status.ExpiresAtUtc:g}.";
        }
        else if (status.IsConnected)
        {
            CodexStatusLabel = "Connected";
            CodexStatusDetail = $"Authorized until {status.ExpiresAtUtc:O}. Inactive for chat while API-key mode is selected.";
        }
        else if (status.HasCachedSession && status.ActiveClientId is not null)
        {
            CodexStatusLabel = "Plan usage disabled";
            CodexStatusDetail = "Choose Continue with ChatGPT to enable plan usage, or use API-key billing.";
        }
        else if (status.HasCachedSession)
        {
            CodexStatusLabel = "Session expired";
            CodexStatusDetail = status.ErrorMessage is null
                ? "The cached ChatGPT session is expired or near expiry and could not be refreshed. Authorize again to reconnect."
                : $"The cached ChatGPT session could not be refreshed: {status.ErrorMessage}";
        }
        else
        {
            CodexStatusLabel = "Not connected";
            CodexStatusDetail = _callbackFlow.IsAvailable
                ? "Choose Continue with ChatGPT. Your active billing stays in place until authorization succeeds."
                : "Open these settings in the Sunder App to connect ChatGPT.";
        }
        if (status.ErrorMessage is { } error) CodexStatusDetail = error;
        IEnumerable<(string, string)> choices = authMode == OpenAiAuthMode.ApiKey
            ? OpenAiProviderConfiguration.UtilityModelOptions.Select(m => (m.Value, m.Label))
            : status.PlanModels is { } plan ? plan.Select(m => (m.ModelId, m.Label))
            : status.IsConnected ? OpenAiModelCatalog.CodexModels.Select(m => (m.ModelId, m.DisplayName)) : [];
        UtilityModelSettings.ShowConnectionModels(choices, utilityModel);
        ApiKeySettings.ApplyCredentialStatus(hasCredential);
    }

    private Task ReconcileAuthStatusAsync(CancellationToken cancellationToken)
        => InvokeOnUiThreadAsync(() => ReconcileAuthStatusCoreAsync(cancellationToken));

    private async Task ReconcileAuthStatusCoreAsync(CancellationToken cancellationToken)
    {
        if (!_disposed)
        {
            Interlocked.Increment(ref _statusGeneration);
            IsCodexConnected = false;
            IsCodexStatusError = true;
            CodexStatusLabel = "Authentication unavailable";
            CodexStatusDetail = "OpenAI authentication state could not be confirmed. Try again.";
        }

        await RefreshStatusCoreAsync(cancellationToken);
    }

    private Task ReconcileAuthorizationAsync(
        Exception exception,
        CancellationToken cancellationToken)
        => InvokeOnUiThreadAsync(() => ReconcileAuthorizationCoreAsync(exception, cancellationToken));

    private async Task ReconcileAuthorizationCoreAsync(
        Exception exception,
        CancellationToken cancellationToken)
    {
        var failure = exception.InnerException ?? exception;
        try
        {
            await RefreshStatusCoreAsync(cancellationToken);
        }
        finally
        {
            if (!_disposed)
            {
                Interlocked.Increment(ref _statusGeneration);
                IsCodexStatusError = true;
                CodexStatusLabel = "Authorization failed";
                CodexStatusDetail = failure.Message;
            }
        }
    }

    private async Task InvokeOnUiThreadAsync(Func<Task> action)
    {
        Task operation = Task.CompletedTask;
        await _uiDispatcher.InvokeAsync(() => operation = action()).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Increment(ref _statusGeneration);
        _operations.Dispose();
        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
        ApiKeySettings.Dispose();
        UtilityModelSettings.Dispose();
    }

    private async Task<bool> SaveAuthModeValueAsync(
        string mode,
        CancellationToken cancellationToken = default)
    {
        BillingMessage = null;
        if (mode == await OpenAiAuthMode.GetSelectedAsync(_packageContext.Settings, cancellationToken)) return false;
        if (mode == OpenAiAuthMode.ApiKey && !await _management.GetCredentialStatusAsync(cancellationToken))
        {
            BillingMessage = "Store an OpenAI API key before selecting API-key billing.";
            return false;
        }
        if (mode == OpenAiAuthMode.CodexConnected && !(await _management.GetAuthStatusAsync(cancellationToken)).IsConnected)
        {
            BillingMessage = "Choose Continue with ChatGPT before selecting plan billing.";
            return false;
        }
        await _packageContext.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, mode, cancellationToken);
        _activeMode = mode;
        OnPropertyChanged(nameof(ActiveBillingLabel));
        return true;
    }

    private ApiKeyStatus ResolveApiKeyStatus(bool hasCredential)
    {
        var authMode = _activeMode;
        if (hasCredential && authMode == OpenAiAuthMode.ApiKey)
        {
            return new ApiKeyStatus("Stored, active", "API-key chat mode and embeddings are ready.");
        }

        if (hasCredential)
        {
            return new ApiKeyStatus("Stored", "Available for embeddings and for chat when API-key mode is selected.");
        }

        return authMode == OpenAiAuthMode.ApiKey
            ? new ApiKeyStatus("Missing", "API-key chat mode and embeddings are unavailable until you add one.", IsWarning: true)
            : new ApiKeyStatus("Not stored", "Add an API key to enable embeddings or API-key chat mode.", IsWarning: true);
    }

    private OpenAiAuthModeOption ResolveAuthModeOption(string? modeId)
        => AuthModes.First(mode => mode.ModeId == (string.Equals(modeId, OpenAiAuthMode.ApiKey, StringComparison.OrdinalIgnoreCase)
            ? OpenAiAuthMode.ApiKey
            : OpenAiAuthMode.CodexConnected));

}

public sealed record OpenAiAuthModeOption(string ModeId, string DisplayName);
