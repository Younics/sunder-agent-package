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

public sealed partial class OpenAiSettingsViewModel : ObservableObject, IPackageViewNavigationPreparationTarget, IDisposable
{
    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } =
        [OpenAiAuthMode.ConfigurationKey, OpenAiProviderConfiguration.ApiKeySecretKey, OpenAiProviderConfiguration.UtilityModelKey];

    private static readonly PresentationOperation RefreshOperation = new("openai.refresh-auth", "Could not check the saved OpenAI connection.");
    private static readonly PresentationOperation AccountOperation = new("openai.account", "The OpenAI account change could not be completed.");
    private static readonly PresentationOperation ModelOperation = new("openai.utility-model", "The utility model could not be saved.");
    private readonly IPackageContext _context;
    private readonly IManagementService _management;
    private readonly PackageCallbackFlowRunner _callbackFlow;
    private readonly PresentationOperationObserver _operations;
    private readonly IPresentationDispatcher _dispatcher;
    private readonly SemaphoreSlim _cacheWrites = new(1);
    private readonly SemaphoreSlim _modelWrites = new(1);
    private Task? _initialization;
    private OpenAiSettingsDisplay _display = OpenAiSettingsDisplay.Empty;
    private string _billing = OpenAiAuthMode.CodexConnected;
    private string _modelId = OpenAiProviderConfiguration.DefaultUtilityModelId;
    private long _statusRevision;
    private long _modelRevision;
    private bool _applying;
    private bool _disposed;

    internal OpenAiSettingsViewModel(IPackageContext context, IManagementService management)
        : this(context, management, new PackageCallbackFlowRunner(context.Callbacks),
            PresentationOperationObserver.CreateUnreported("OpenAI settings")) { }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal OpenAiSettingsViewModel(IPackageContext context, IManagementService management, IPackageNotificationService notifications)
        : this(context, management, new PackageCallbackFlowRunner(context.Callbacks),
            new PresentationOperationObserver(context, notifications, "OpenAI settings")) { }

    internal OpenAiSettingsViewModel(IPackageContext context, IManagementService management, PackageCallbackFlowRunner callbackFlow,
        PresentationOperationObserver operationObserver, IPresentationDispatcher? uiDispatcher = null)
    {
        _context = context;
        _management = management;
        _callbackFlow = callbackFlow;
        _operations = operationObserver;
        _dispatcher = uiDispatcher ?? PresentationDispatcher.Capture();
        ApiKeySettings = new(management.GetCredentialStatusAsync, SaveKeyAsync, ClearKeyAsync,
            "Used for API-key chat and embeddings. Leave blank to keep your saved key.", "sk-…",
            hasKey => new(_display.HasKey is null ? "Not checked" : hasKey ? "Saved" : "Not configured", string.Empty));
        UpdateModels();
    }

    internal ApiKeySettingsState ApiKeySettings { get; }
    public bool IsSubscription => !IsApiKey;
    public string? BillingHint => IsApiKey && _billing != OpenAiAuthMode.ApiKey
        ? "Save an API key to switch billing. Chat still uses your subscription."
        : IsSubscription && _billing == OpenAiAuthMode.ApiKey
            ? "Chat still uses your API key until you select a connected account." : null;
    [ObservableProperty] private bool _isApiKey;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isAdding;
    [ObservableProperty] private bool _isAuthorizing;
    [ObservableProperty] private string _appName = "Sunder";
    [ObservableProperty] private string? _billingMessage;
    [ObservableProperty] private string? _modelWarning;
    [ObservableProperty] private OpenAiChatGptAccountOption? _removal;
    [ObservableProperty] private OpenAiChatGptAccountOption? _renaming;
    [ObservableProperty] private string _nickname = string.Empty;
    public ObservableCollection<OpenAiSettingsAccount> Accounts { get; } = [];
    [ObservableProperty] private IReadOnlyList<OpenAiChatGptAccountOption> _eligibleAccounts = [];
    [ObservableProperty] private OpenAiChatGptAccountOption? _selectedAccount;
    public bool HasSavedAccounts => Accounts.Count != 0;
    public bool HasEligibleAccounts => EligibleAccounts.Count != 0;
    public bool SupportsSignIn => _callbackFlow.IsAvailable;
    public bool CanAuthorize => !_disposed && !IsBusy && IsSubscription && SupportsSignIn;
    public bool CanConnectNew => CanAuthorize && !string.IsNullOrWhiteSpace(AppName);
    public string AuthorizationButtonLabel => IsAuthorizing ? "Waiting for ChatGPT…" : "Continue to ChatGPT";

    internal IReadOnlyList<OpenAiPlanModelOption> UtilityModels { get; private set; } = [];
    private OpenAiPlanModelOption? _selectedUtilityModel;
    internal OpenAiPlanModelOption? SelectedUtilityModel
    {
        get => _selectedUtilityModel;
        set
        {
            if (!SetProperty(ref _selectedUtilityModel, value) || value is null || _applying || _disposed) return;
            _modelId = value.ModelId;
            var revision = ++_modelRevision;
            _operations.Submit(ModelOperation, token => SaveModelAsync(value.ModelId, revision, token));
        }
    }

    partial void OnIsApiKeyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSubscription));
        OnPropertyChanged(nameof(BillingHint));
        NotifyAuthorization();
    }
    partial void OnIsBusyChanged(bool value) => NotifyAuthorization();
    partial void OnAppNameChanged(string value) => OnPropertyChanged(nameof(CanConnectNew));
    partial void OnIsAuthorizingChanged(bool value) => OnPropertyChanged(nameof(AuthorizationButtonLabel));
    private void NotifyAuthorization()
    {
        OnPropertyChanged(nameof(SupportsSignIn));
        OnPropertyChanged(nameof(CanAuthorize));
        OnPropertyChanged(nameof(CanConnectNew));
        AddAccountCommand.NotifyCanExecuteChanged();
        AuthorizeCommand.NotifyCanExecuteChanged();
    }

    // Navigation only reads local display data. In particular, a cold Worker or an
    // expired credential cannot delay presentation. Older installs hydrate after first paint.
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialization is null || _initialization.IsFaulted || _initialization.IsCanceled)
            _initialization = LoadDisplayAsync(_operations.CancellationToken);
        return _initialization.WaitAsync(cancellationToken);
    }

    public async ValueTask<bool> PrepareNavigationAsync(PackageViewNavigationContext context, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return true;
    }

    public ValueTask OnNavigationPresentedAsync(PackageViewNavigationContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StartRefresh();
        return ValueTask.CompletedTask;
    }

    private async Task LoadDisplayAsync(CancellationToken token)
    {
        var billing = OpenAiAuthMode.GetSelectedAsync(_context.Settings, token);
        var model = _context.Settings.GetStoredValueAsync(OpenAiProviderConfiguration.UtilityModelKey, token);
        var cache = OpenAiSettingsDisplay.ReadAsync(_context, token);
        await Task.WhenAll(billing, model, cache);
        var savedBilling = await billing;
        var savedModel = await model;
        var display = await cache;
        await _dispatcher.InvokeAsync(() =>
        {
            _display = display;
            _billing = savedBilling;
            IsApiKey = _billing == OpenAiAuthMode.ApiKey;
            if (!string.IsNullOrWhiteSpace(savedModel)) _modelId = savedModel.Trim();
            ApplyDisplay();
        }, token);
    }

    private void StartRefresh() => _operations.Submit(RefreshOperation, RefreshAsync);

    [RelayCommand]
    private Task RefreshStatusAsync() => _operations.RunAsync(RefreshOperation, RefreshAsync);

    private async Task RefreshAsync(CancellationToken token)
    {
        if (IsBusy || _disposed) return;
        var revision = ++_statusRevision;
        await Task.Yield();
        try
        {
            var credential = _management.GetCredentialStatusAsync(token).AsTask();
            var saved = _management.GetSavedAuthStatusAsync(token).AsTask();
            await Task.WhenAll(credential, saved);
            var hasKey = await credential;
            var status = await saved;
            await _dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrent(revision)) return;
                _display = _display with { HasKey = hasKey };
                ApplyStatus(status);
            }, token);
            if (!IsCurrent(revision)) return;
            await CacheDisplayAsync(token);
            if (!IsCurrent(revision) || IsApiKey || (_display.ActiveClientId is null && !_display.Accounts.Any(a => a.NeedsCheck))) return;
            var checkedStatus = await _management.GetAuthStatusAsync(token);
            await _dispatcher.InvokeAsync(() =>
            {
                if (IsCurrent(revision)) ApplyStatus(checkedStatus);
            }, token);
            if (!IsCurrent(revision)) return;
            await CacheDisplayAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && PresentationExceptionPolicy.IsExpectedOperationFailure(ex))
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrent(revision)) return;
                _display = _display with { CheckUnavailable = true };
                ApplyDisplay();
            }, token);
        }
    }

    private bool IsCurrent(long revision) => !_disposed && revision == _statusRevision;

    private void ApplyStatus(OpenAiAuthOperationResult status)
    {
        var models = status.PlanModels ?? (status.ActiveClientId == _display.ActiveClientId ? _display.PlanModels : null);
        _display = new(status.Accounts?.ToArray() ?? [], status.ActiveClientId, _display.HasKey, models?.ToArray(),
            status.ErrorMessage is not null);
        ApplyDisplay();
    }

    private void ApplyDisplay()
    {
        // Keep each rendered row (and its focused control) through status checks.
        var ids = _display.Accounts.Select(a => a.ClientId).ToHashSet(StringComparer.Ordinal);
        for (var i = Accounts.Count - 1; i >= 0; i--)
            if (!ids.Contains(Accounts[i].Account.ClientId)) Accounts.RemoveAt(i);
        for (var i = 0; i < _display.Accounts.Length; i++)
        {
            var account = _display.Accounts[i];
            var row = Accounts.FirstOrDefault(r => r.Account.ClientId == account.ClientId);
            if (row is null) Accounts.Insert(i, row = new(account));
            else if (row != Accounts[i]) Accounts.Move(Accounts.IndexOf(row), i);
            row.Update(account, account.CheckUnavailable || (_display.CheckUnavailable && account.ClientId == _display.ActiveClientId));
        }
        var eligible = _display.Accounts.Where(a => a.CanUsePlan).ToArray();
        _applying = true;
        try
        {
            if (!EligibleAccounts.Select(a => (a.ClientId, a.Label)).SequenceEqual(eligible.Select(a => (a.ClientId, a.Label))))
                EligibleAccounts = eligible;
            SelectedAccount = _billing == OpenAiAuthMode.CodexConnected
                ? EligibleAccounts.FirstOrDefault(a => a.ClientId == _display.ActiveClientId) : null;
        }
        finally { _applying = false; }
        OnPropertyChanged(nameof(HasSavedAccounts));
        OnPropertyChanged(nameof(HasEligibleAccounts));
        ApiKeySettings.ApplyCredentialStatus(_display.HasKey == true);
        UpdateModels();
    }

    private void UpdateModels()
    {
        var verified = _billing == OpenAiAuthMode.ApiKey || (_display.PlanModels is not null && !_display.CheckUnavailable
            && _display.Accounts.Any(a => a.ClientId == _display.ActiveClientId && a.CanUsePlan && !a.NeedsCheck));
        var models = _billing == OpenAiAuthMode.CodexConnected && _display.PlanModels is { } plan
            ? plan.ToList() : OpenAiProviderConfiguration.UtilityModelOptions.Select(m => new OpenAiPlanModelOption(m.Value, m.Label)).ToList();
        var defaultIndex = models.FindIndex(m => m.ModelId == OpenAiProviderConfiguration.DefaultUtilityModelId);
        if (defaultIndex >= 0)
            models[defaultIndex] = models[defaultIndex] with { Label = models[defaultIndex].Label + " — default" };
        var selected = models.FirstOrDefault(m => string.Equals(m.ModelId, _modelId, StringComparison.OrdinalIgnoreCase));
        ModelWarning = selected is null && verified ? "This connection does not offer the saved utility model. Choose another to resume session naming." : null;
        if (selected is null)
        {
            var label = OpenAiModelCatalog.Find(_modelId)?.DisplayName ?? _modelId;
            selected = new(_modelId, label);
            models.Insert(0, selected);
        }
        _applying = true;
        try
        {
            if (!UtilityModels.SequenceEqual(models))
            {
                UtilityModels = models;
                OnPropertyChanged(nameof(UtilityModels));
            }
            SelectedUtilityModel = UtilityModels.First(m => m == selected);
        }
        finally { _applying = false; }
    }

    private async Task SaveModelAsync(string modelId, long revision, CancellationToken token)
    {
        await _modelWrites.WaitAsync(token);
        try
        {
            if (revision != _modelRevision) return;
            await _context.Settings.SetValueAsync(OpenAiProviderConfiguration.UtilityModelKey, modelId, token);
            if (!_disposed && revision == _modelRevision) UpdateModels();
        }
        catch when (!token.IsCancellationRequested)
        {
            var stored = await _context.Settings.GetStoredValueAsync(OpenAiProviderConfiguration.UtilityModelKey, token);
            if (!_disposed && revision == _modelRevision)
            {
                _modelId = stored ?? OpenAiProviderConfiguration.DefaultUtilityModelId;
                UpdateModels();
            }
            throw;
        }
        finally { _modelWrites.Release(); }
    }

    [RelayCommand]
    private Task ChooseBillingAsync(string mode) => RunPresentationOperationAsync(async token =>
    {
        CloseEditors();
        IsApiKey = mode == OpenAiAuthMode.ApiKey;
        if (IsApiKey)
        {
            var hasKey = await _management.GetCredentialStatusAsync(token);
            _display = _display with { HasKey = hasKey };
            if (hasKey) await SetBillingAsync(OpenAiAuthMode.ApiKey, token);
        }
        else
        {
            var saved = await _management.GetSavedAuthStatusAsync(token);
            if (saved.IsConnected) await SetBillingAsync(OpenAiAuthMode.CodexConnected, token);
            ApplyStatus(saved);
        }
        ApplyDisplay();
    });

    partial void OnSelectedAccountChanged(OpenAiChatGptAccountOption? value)
    {
        if (_applying || IsBusy || _disposed || value is null || !IsSubscription) return;
        _operations.Submit(AccountOperation, token => ChangeCoreAsync(async ct =>
        {
            var saved = await _management.SelectAccountAsync(value.ClientId, ct);
            if (saved.ActiveClientId != value.ClientId || !saved.IsConnected)
                throw new PresentationOperationException("The selected account is no longer available.");
            await SetBillingAsync(OpenAiAuthMode.CodexConnected, ct);
            ApplyStatus(saved);
        }, token));
    }

    private async Task SetBillingAsync(string mode, CancellationToken token)
    {
        await _context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, mode, token);
        _billing = mode;
        OnPropertyChanged(nameof(BillingHint));
        BillingMessage = null;
    }

    private ValueTask<bool> SaveKeyAsync(string credential, CancellationToken token)
        => ChangeKeyAsync(ct => _management.SetCredentialAsync(credential, ct), token);

    private ValueTask<bool> ClearKeyAsync(CancellationToken token) => ChangeKeyAsync(_management.ClearCredentialAsync, token);

    private async ValueTask<bool> ChangeKeyAsync(Func<CancellationToken, ValueTask<bool>> change, CancellationToken token)
    {
        if (IsBusy || _disposed) throw new PresentationOperationException("An account change is already in progress.");
        await ChangeCoreAsync(async ct =>
        {
            var hasKey = await change(ct);
            _display = _display with { HasKey = hasKey };
            if (hasKey && IsApiKey) await SetBillingAsync(OpenAiAuthMode.ApiKey, ct);
            UpdateModels();
        }, token);
        return _display.HasKey == true;
    }

    [RelayCommand(CanExecute = nameof(CanAuthorize))]
    private void AddAccount()
    {
        if (!CanAuthorize || IsAdding) return;
        CloseEditors();
        AppName = "Sunder";
        IsAdding = true;
    }

    [RelayCommand(CanExecute = nameof(CanAuthorize), IncludeCancelCommand = true)]
    private Task AuthorizeAsync(OpenAiChatGptAccountOption? account, CancellationToken cancellationToken)
        => !CanAuthorize ? Task.CompletedTask : _operations.RunAsync(AccountOperation, token => ChangeCoreAsync(async ct =>
        {
            if (account is null && string.IsNullOrWhiteSpace(AppName)) return;
            var parameters = new Dictionary<string, string> { ["sunder.callbackHost"] = "127.0.0.1" };
            if (account is null) parameters["agentName"] = AppName.Trim();
            else parameters["clientId"] = account.ClientId;
            IsAuthorizing = true;
            try
            {
                await _callbackFlow.RunAsync(PackageCallbackHandlerIds.Authentication, parameters, "ChatGPT sign-in", ct);
                IsAdding = false;
                ApplyStatus(await _management.GetSavedAuthStatusAsync(ct));
            }
            catch (InvalidOperationException error) when (!ct.IsCancellationRequested && !PresentationExceptionPolicy.IsFatal(error))
            {
                throw new PresentationOperationException(error.Message, error);
            }
            finally { if (!_disposed) IsAuthorizing = false; }
        }, token), cancellationToken: cancellationToken);

    [RelayCommand]
    private void RequestRemoval(OpenAiChatGptAccountOption account)
    {
        CloseEditors();
        Removal = account;
    }

    [RelayCommand]
    private Task DisconnectAsync() => RunPresentationOperationAsync(async token =>
    {
        if (Removal is not { } account) return;
        var result = await _management.DisconnectAuthAsync(account.ClientId, token);
        Removal = null;
        ApplyStatus(await _management.GetSavedAuthStatusAsync(token));
        BillingMessage = result.ErrorMessage;
    });

    [RelayCommand]
    private void EditNickname(OpenAiChatGptAccountOption account)
    {
        CloseEditors();
        Renaming = account;
        Nickname = account.Nickname ?? string.Empty;
    }

    [RelayCommand]
    private Task SaveNicknameAsync() => RunPresentationOperationAsync(async token =>
    {
        if (Renaming is not { } account) return;
        ApplyStatus(await _management.RenameAccountAsync(account.ClientId, Nickname.Trim(), token));
        Renaming = null;
    });

    [RelayCommand]
    private void CloseEditors()
    {
        Removal = null;
        Renaming = null;
        IsAdding = false;
        BillingMessage = null;
    }

    private Task RunPresentationOperationAsync(Func<CancellationToken, Task> change)
        => _operations.RunAsync(AccountOperation, token => ChangeCoreAsync(change, token));

    private async Task ChangeCoreAsync(Func<CancellationToken, Task> change, CancellationToken token)
    {
        if (IsBusy || _disposed) return;
        ++_statusRevision;
        IsBusy = true;
        BillingMessage = null;
        try
        {
            await change(token);
            await CacheDisplayAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && PresentationExceptionPolicy.IsExpectedOperationFailure(ex))
        {
            if (!_disposed) BillingMessage = ex.Message;
            throw;
        }
        finally
        {
            if (!_disposed)
            {
                IsBusy = false;
                StartRefresh();
            }
        }
    }

    private async Task CacheDisplayAsync(CancellationToken token)
    {
        await _cacheWrites.WaitAsync(token);
        try { await _display.SaveAsync(_context, token); }
        finally { _cacheWrites.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ++_statusRevision;
        _operations.Dispose();
        ApiKeySettings.Dispose();
    }
}

public sealed class OpenAiSettingsAccount(OpenAiChatGptAccountOption account) : ObservableObject
{
    public OpenAiChatGptAccountOption Account { get; private set; } = account;
    private bool _checkUnavailable;
    public string Label => Account.Label;
    public string Status => _checkUnavailable ? "Check unavailable" : Account.NeedsCheck ? "Not checked" : "Connected";
    public bool NeedsSignIn => !Account.CanUsePlan;
    public bool CanRename => Account.ClientId != OpenAiChatGptAccountOption.LegacyId;
    public string RemoveLabel => $"Disconnect {Label}";

    internal void Update(OpenAiChatGptAccountOption updated, bool unavailable)
    {
        if (Account == updated && _checkUnavailable == unavailable) return;
        Account = updated;
        _checkUnavailable = unavailable;
        OnPropertyChanged(string.Empty);
    }
}
