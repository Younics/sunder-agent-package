using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentPermissionsViewModel : ObservableObject,
    IPackageViewNavigationPreparationTarget,
    IDisposable
{
    private readonly IAgentPermissionGateway _permissionService;
    private readonly IAgentGlobalPermissionGateway? _globalPermissionGateway;
    private readonly AgentChatSelectionStateService? _selection;
    private readonly IAgentRuntimeAvailability? _runtimeAvailability;
    private readonly PresentationTaskScope _tasks;
    private readonly PresentationOperationObserver _operations;
    private readonly CancellationToken _lifetimeToken;
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly Lazy<Task> _initialization;
    private volatile bool _awaitingInitialRead = true;
    private long _permissionGeneration;
    private long _appliedPermissionGeneration;
    private long _appliedPermissionRevision = -1;
    private long _reloadGeneration;
    private bool _disposed;

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } = [];

    public AgentPermissionsViewModel(IAgentPermissionGateway permissionService)
        : this(permissionService, PresentationDispatcher.Capture(), operationObserver: null)
    {
    }

    public AgentPermissionsViewModel(
        IAgentPermissionGateway permissionService,
        IPackageContext packageContext,
        IPackageNotificationService notifications,
        AgentChatSelectionStateService? selection = null)
        : this(
            permissionService,
            PresentationDispatcher.Capture(),
            new PresentationOperationObserver(packageContext, notifications, "Agent settings"),
            selection ?? new AgentChatSelectionStateService(packageContext))
    {
    }

    internal AgentPermissionsViewModel(
        IAgentPermissionGateway permissionService,
        IPresentationDispatcher uiDispatcher,
        PresentationOperationObserver? operationObserver = null,
        AgentChatSelectionStateService? selection = null)
    {
        _permissionService = permissionService;
        _selection = selection;
        _globalPermissionGateway = permissionService as IAgentGlobalPermissionGateway;
        _runtimeAvailability = permissionService as IAgentRuntimeAvailability;
        _uiDispatcher = uiDispatcher;
        _tasks = new PresentationTaskScope((exception, token) => _uiDispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                StatusText = $"Agent Runtime operation failed: {exception.Message}";
            }
        }, token), _uiDispatcher.ShutdownToken);
        _operations = operationObserver
            ?? PresentationOperationObserver.CreateUnreported("Agent permissions");
        _lifetimeToken = _tasks.CancellationToken;
        if (_runtimeAvailability is not null)
        {
            _runtimeAvailability.ConnectionStateChanged += OnRuntimeConnectionStateChanged;
        }
        if (_globalPermissionGateway is not null)
        {
            _globalPermissionGateway.GlobalPermissionsInvalidated += OnGlobalPermissionsInvalidated;
        }
        if (_selection is not null) _selection.SendOnEnterChanged += OnSendOnEnterChanged;
        _initialization = new(() => _tasks.Track(_ => InitializeCoreAsync()));
    }

    public ObservableCollection<PermissionBoundaryRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    private bool _isSendOnEnterEnabled = true;

    [ObservableProperty]
    private bool _isUnrestrictedModeEnabled = true;

    private bool _savedUnrestrictedMode;
    private bool _savedSendOnEnter = true;
    private bool _hasSettings;

    public bool CanEdit => _hasSettings && !IsBusy && !_disposed;

    partial void OnIsUnrestrictedModeEnabledChanged(bool value)
        => ResetToPackageDefaultsCommand.NotifyCanExecuteChanged();

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEdit));
        SaveCommand.NotifyCanExecuteChanged();
        ResetToPackageDefaultsCommand.NotifyCanExecuteChanged();
    }

    public async ValueTask<bool> PrepareNavigationAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _initialization.Value.WaitAsync(cancellationToken);
        return true;
    }

    public ValueTask OnNavigationPresentedAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task SaveAsync()
        => _operations.RunAsync(
            new PresentationOperation(
                "agent-permissions.save",
                "Agent settings could not be saved. The saved settings were reloaded."),
            token => ApplyChangesAsync(reset: false, token),
            ReconcilePermissionsAsync);

    [RelayCommand(CanExecute = nameof(CanResetPermissions))]
    private Task ResetToPackageDefaultsAsync()
        => _operations.RunAsync(
            new PresentationOperation("agent-permissions.reset",
                "Permission defaults could not be reset. The saved settings were reloaded."),
            token => ApplyChangesAsync(reset: true, token),
            ReconcilePermissionsAsync);

    private bool CanResetPermissions() => CanEdit && !IsUnrestrictedModeEnabled;

    private async Task ApplyChangesAsync(bool reset, CancellationToken cancellationToken)
    {
        PermissionOverrideChange[]? changes = null;
        bool? sendOnEnter = null;
        bool unrestricted = false, modeChanged = false;
        await _uiDispatcher.InvokeAsync(() =>
        {
            if (!CanEdit || reset && !CanResetPermissions()) return;

            IsBusy = true;
            if (!reset && IsSendOnEnterEnabled != _savedSendOnEnter)
                sendOnEnter = IsSendOnEnterEnabled;
            unrestricted = IsUnrestrictedModeEnabled;
            modeChanged = !reset && unrestricted != _savedUnrestrictedMode;
            changes = unrestricted ? [] : Rows
                .Where(row => reset || row.HasChanges)
                .Select(row => new PermissionOverrideChange(
                    row.ActionId,
                    row.BoundaryId,
                    row.DefaultDecision,
                    reset ? row.DefaultDecision : row.SelectedDecision))
                .ToArray();
        }).ConfigureAwait(false);
        if (changes is null) return;

        try
        {
            if (sendOnEnter is { } enabled && _selection is not null)
                await _selection.SaveSendOnEnterAsync(enabled, cancellationToken).ConfigureAwait(false);
            if (modeChanged)
            {
                if (_globalPermissionGateway is null)
                    _permissionService.SetSessionUnrestrictedMode(Guid.Empty, unrestricted);
                else
                    await _globalPermissionGateway.SetDefaultUnrestrictedModeAsync(unrestricted, cancellationToken)
                        .ConfigureAwait(false);
            }
            foreach (var (action, boundary, packageDefault, selected) in changes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (selected == packageDefault)
                {
                    if (_globalPermissionGateway is null)
                        _permissionService.DeleteOverride(action, boundary);
                    else
                        await _globalPermissionGateway.DeleteOverrideAsync(action, boundary, cancellationToken).ConfigureAwait(false);
                }
                else if (_globalPermissionGateway is null)
                    _permissionService.SaveOverride(action, boundary, selected);
                else
                    await _globalPermissionGateway.SaveOverrideAsync(action, boundary, selected, cancellationToken).ConfigureAwait(false);
            }

            _ = await ReloadAsync(cancellationToken, reset ? "Permission defaults restored." : "Agent settings saved.")
                .ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task ReconcilePermissionsAsync(CancellationToken cancellationToken)
    {
        _ = await ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<bool> ReloadAsync(
        CancellationToken cancellationToken,
        string? statusText = null)
        => ReloadCoreAsync(
            cancellationToken,
            Interlocked.Increment(ref _reloadGeneration),
            statusText);

    private async Task<bool> ReloadCoreAsync(
        CancellationToken cancellationToken,
        long reloadGeneration,
        string? statusText,
        bool automatic = false,
        IAgentPresentationInitialization? observation = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var permissionGeneration = Volatile.Read(ref _permissionGeneration);
        if (_selection is not null)
            await _selection.LoadPreferencesAsync(cancellationToken, observation).ConfigureAwait(false);
        var projection = _globalPermissionGateway is null
            ? new AgentPermissionProjection(
                0,
                _permissionService.GetSessionState(Guid.Empty),
                await _permissionService.ListActionsAsync(cancellationToken).ConfigureAwait(false),
                _permissionService.ListOverrides(),
                [])
            : await _globalPermissionGateway.LoadGlobalPermissionsAsync(cancellationToken)
                .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var applied = false;
        await _uiDispatcher.InvokeAsync(() =>
        {
            if (_disposed
                || cancellationToken.IsCancellationRequested
                || reloadGeneration != Volatile.Read(ref _reloadGeneration)
                || permissionGeneration != Volatile.Read(ref _permissionGeneration)
                || (permissionGeneration == _appliedPermissionGeneration && projection.Revision < _appliedPermissionRevision))
            {
                return;
            }

            _appliedPermissionGeneration = permissionGeneration;
            _appliedPermissionRevision = projection.Revision;
            ApplyProjection(projection, automatic && _hasSettings && !IsBusy);
            if (statusText is not null
                && reloadGeneration == Volatile.Read(ref _reloadGeneration))
            {
                StatusText = statusText;
            }
            applied = true;
        }).ConfigureAwait(false);
        return applied;
    }

    private void ApplyProjection(AgentPermissionProjection projection, bool preserveEdits)
    {
        var keepEnter = preserveEdits && IsSendOnEnterEnabled != _savedSendOnEnter;
        var keepMode = preserveEdits && IsUnrestrictedModeEnabled != _savedUnrestrictedMode;
        _savedSendOnEnter = _selection?.SendOnEnter ?? true;
        _savedUnrestrictedMode = projection.SessionState?.IsUnrestrictedModeEnabled ?? true;
        if (!keepEnter) IsSendOnEnterEnabled = _savedSendOnEnter;
        if (!keepMode) IsUnrestrictedModeEnabled = _savedUnrestrictedMode;
        if (!_hasSettings)
        {
            _hasSettings = true;
            OnPropertyChanged(nameof(CanEdit));
            SaveCommand.NotifyCanExecuteChanged();
            ResetToPackageDefaultsCommand.NotifyCanExecuteChanged();
        }
        var overrides = projection.Overrides
            .ToDictionary(item => (item.ActionId, item.BoundaryId), item => item.Decision);
        var edits = Rows.Where(row => preserveEdits && row.HasChanges)
            .ToDictionary(row => (row.ActionId, row.BoundaryId), row => row.SelectedDecision);
        Rows.Clear();
        foreach (var action in projection.Actions)
        {
            foreach (var boundary in action.Boundaries)
            {
                var selected = overrides.TryGetValue((action.ActionId, boundary.BoundaryId), out var decision)
                    ? decision
                    : boundary.DefaultDecision;
                var row = new PermissionBoundaryRowViewModel(
                    action.ActionId,
                    action.DisplayName,
                    boundary.BoundaryId,
                    boundary.DisplayName,
                    boundary.Description,
                    boundary.DefaultDecision,
                    selected);
                if (edits.TryGetValue((action.ActionId, boundary.BoundaryId), out var edit))
                    row.SelectedDecision = edit;
                Rows.Add(row);
            }
        }
    }

    // Automatic refreshes share the subscription that delivers preference
    // changes. Explicit Save and recovery always read the owner via ReloadAsync.
    private async Task<bool> TryReloadAsync(CancellationToken cancellationToken, bool allowReuse = true)
    {
        var reloadGeneration = Interlocked.Increment(ref _reloadGeneration);
        try
        {
            return await ReloadCoreAsync(cancellationToken, reloadGeneration, string.Empty,
                    automatic: true, observation: allowReuse ? _permissionService as IAgentPresentationInitialization : null)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (
            cancellationToken.IsCancellationRequested
            && !PresentationExceptionPolicy.IsFatal(exception))
        {
            return false;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return false;
        }
        catch (Exception ex) when (!PresentationExceptionPolicy.IsFatal(ex))
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_disposed
                    && !cancellationToken.IsCancellationRequested
                    && reloadGeneration == Volatile.Read(ref _reloadGeneration))
                {
                    StatusText = $"Agent Runtime is unavailable: {ex.Message}";
                }
            }).ConfigureAwait(false);
            return false;
        }
    }

    private async Task InitializeCoreAsync()
    {
        var cancellationToken = _lifetimeToken;
        try
        {
            var initialSelection = _selection is { UsesOwner: true, CurrentSelection: null };
            if (_permissionService is IAgentPresentationInitialization initialization)
                await initialization.StartObservationAsync(cancellationToken).ConfigureAwait(false);
            // This read covers the initial replay. Keep invalidations during the read live.
            _awaitingInitialRead = false;
            _ = await TryReloadAsync(cancellationToken, allowReuse: initialSelection).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (
            cancellationToken.IsCancellationRequested
            && !PresentationExceptionPolicy.IsFatal(exception))
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex) when (!PresentationExceptionPolicy.IsFatal(ex))
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    StatusText = $"Agent Runtime is unavailable: {ex.Message}";
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _awaitingInitialRead = false;
        }
    }

    private void OnRuntimeConnectionStateChanged(AgentRuntimeConnectionState state)
    {
        if (state == AgentRuntimeConnectionState.Connected && _awaitingInitialRead) return;
        _tasks.Run(async cancellationToken =>
        {
            if (state == AgentRuntimeConnectionState.Connected)
            {
                _ = await TryReloadAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            if (state is AgentRuntimeConnectionState.Unavailable or AgentRuntimeConnectionState.Reconnecting)
            {
                await _uiDispatcher.InvokeAsync(() =>
                {
                    if (!_disposed && !cancellationToken.IsCancellationRequested)
                    {
                        StatusText = IAgentRuntimeAvailability.Notice(state);
                    }
                }).ConfigureAwait(false);
            }
        });
    }

    // A preference change must not reload or discard pending permission edits.
    private void OnSendOnEnterChanged()
        => _tasks.Run(token => _uiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || _selection is null) return;
            var edited = IsSendOnEnterEnabled != _savedSendOnEnter;
            _savedSendOnEnter = _selection.SendOnEnter;
            if (!edited) IsSendOnEnterEnabled = _savedSendOnEnter;
        }, token));

    private void OnGlobalPermissionsInvalidated()
    {
        if (_awaitingInitialRead) return;
        // Fence the old read immediately. A replacement Runtime can start at revision zero.
        Interlocked.Increment(ref _permissionGeneration);
        Interlocked.Increment(ref _reloadGeneration);
        // A late subscription can invalidate the snapshot just before Connected.
        // Let that notification refresh once, with the new owner preferences available.
        if (_permissionService is IAgentPresentationInitialization
            && _runtimeAvailability?.ConnectionState is AgentRuntimeConnectionState.Connecting or AgentRuntimeConnectionState.Reconnecting)
            return;
        _tasks.Run(async cancellationToken =>
        {
            _ = await TryReloadAsync(cancellationToken).ConfigureAwait(false);
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_selection is not null) _selection.SendOnEnterChanged -= OnSendOnEnterChanged;
        Interlocked.Increment(ref _reloadGeneration);
        _operations.Dispose();
        _tasks.Dispose();
        if (_runtimeAvailability is not null)
        {
            _runtimeAvailability.ConnectionStateChanged -= OnRuntimeConnectionStateChanged;
        }
        if (_globalPermissionGateway is not null)
        {
            _globalPermissionGateway.GlobalPermissionsInvalidated -= OnGlobalPermissionsInvalidated;
        }
        SaveCommand.NotifyCanExecuteChanged();
        ResetToPackageDefaultsCommand.NotifyCanExecuteChanged();
    }

    private readonly record struct PermissionOverrideChange(
        string ActionId,
        string BoundaryId,
        AgentPermissionDecision DefaultDecision,
        AgentPermissionDecision SelectedDecision);
}

public sealed partial class PermissionBoundaryRowViewModel(
    string actionId,
    string actionDisplayName,
    string boundaryId,
    string boundaryDisplayName,
    string boundaryDescription,
    AgentPermissionDecision defaultDecision,
    AgentPermissionDecision selectedDecision) : ObservableObject
{
    public string ActionId { get; } = actionId;

    public string ActionDisplayName { get; } = actionDisplayName;

    public string BoundaryId { get; } = boundaryId;

    public string BoundaryDisplayName { get; } = boundaryDisplayName;

    public string BoundaryDescription { get; } = boundaryDescription;

    public AgentPermissionDecision DefaultDecision { get; } = defaultDecision;
    private readonly AgentPermissionDecision _initialDecision = selectedDecision;
    internal bool HasChanges => SelectedDecision != _initialDecision;

    public IReadOnlyList<AgentPermissionDecision> Decisions { get; } = Enum.GetValues<AgentPermissionDecision>();

    [ObservableProperty]
    private AgentPermissionDecision _selectedDecision = selectedDecision;
}
