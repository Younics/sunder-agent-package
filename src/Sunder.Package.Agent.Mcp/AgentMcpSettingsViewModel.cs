using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Mcp;

public sealed partial class AgentMcpSettingsViewModel : ObservableObject,
    IPackageViewNavigationPreparationTarget,
    IDisposable
{
    private const string ListRefreshChannel = "mcp-servers";
    private const string ConnectionStatusChannel = "mcp-status";
    private readonly IMcpManagementGateway _gateway;
    private readonly IOwnerStreamAvailability? _ownerAvailability;
    private readonly McpSettingsOperationsViewModel _operations;
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly LatestRequestCoordinator _requests = new();
    private readonly KeyedAdaptiveListDetailState<string, ConfiguredMcpServerRecord> _listDetail;
    private readonly SerializedRefreshLoop _runtimeRefresh;
    private readonly Task _initialization;
    private bool _suppressEditorTracking;
    private bool _disposed;
    private long _editorRevision;
    private long _loadedEditorRevision;
    private string? _loadedDocumentServerId;
    private bool _runtimeRefreshPending;
    private bool _statusRefreshPending;
    private bool _suppressDocumentLoad;
    private Task _currentDocumentLoad = Task.CompletedTask;
    private Task _currentConnectionStatusLoad = Task.CompletedTask;

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } = [];

    internal AgentMcpSettingsViewModel(IMcpManagementGateway gateway)
        : this(gateway, PresentationDispatcher.Capture())
    {
    }

    internal AgentMcpSettingsViewModel(
        IMcpManagementGateway gateway,
        IPresentationDispatcher uiDispatcher)
    {
        _gateway = gateway;
        _ownerAvailability = gateway as IOwnerStreamAvailability;
        _uiDispatcher = uiDispatcher;
        _listDetail = new KeyedAdaptiveListDetailState<string, ConfiguredMcpServerRecord>(
            Servers,
            static server => server.ServerId,
            keyComparer: StringComparer.OrdinalIgnoreCase,
            itemComparer: EqualityComparer<ConfiguredMcpServerRecord>.Create(
                SameCatalogVersion, server => StringComparer.OrdinalIgnoreCase.GetHashCode(server.ServerId)),
            selectFirstInWideLayout: false);
        _listDetail.PropertyChanged += OnListDetailPropertyChanged;
        _runtimeRefresh = new SerializedRefreshLoop(
            cancellationToken => ReloadServersAsync(null, cancellationToken),
            ReportRuntimeRefreshFailure);
        _operations = new McpSettingsOperationsViewModel(
            this,
            gateway,
            uiDispatcher);
        _gateway.ServersChanged += OnServersChanged;
        _gateway.StatusChanged += OnConnectionStatusChanged;
        IsRuntimeAvailable = _ownerAvailability?.IsOwnerStreamAvailable ?? true;
        if (_ownerAvailability is not null)
        {
            _ownerAvailability.OwnerStreamAvailabilityChanged += OnOwnerStreamAvailabilityChanged;
        }
        _operations.PropertyChanged += OnOperationsPropertyChanged;
        _initialization = _operations.InitializeAsync();
    }

    // A catalog read deserializes fresh arrays. A saved row only changes when a write advances its version.
    private static bool SameCatalogVersion(ConfiguredMcpServerRecord? left, ConfiguredMcpServerRecord? right)
        => left == right || left is { PersistenceVersion: > 0 } && right is not null
            && left.PersistenceVersion == right.PersistenceVersion && left.UpdatedAtUtc == right.UpdatedAtUtc
            && string.Equals(left.ServerId, right.ServerId, StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<ConfiguredMcpServerRecord> Servers { get; } = [];

    internal IReadOnlyList<McpCatalogDiagnostic> CatalogDiagnostics => _gateway.Diagnostics;

    internal Task Initialization => _initialization;

    public Task InitializeAsync() => _initialization;

    public async ValueTask<bool> PrepareNavigationAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        await _initialization.WaitAsync(cancellationToken);
        return true;
    }

    public ValueTask OnNavigationPresentedAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public bool HasSelectedServer => SelectedServer is not null;
    public bool IsNewServer => _listDetail.IsNewDetail;
    public string DetailTitle => SelectedServer?.DisplayName ?? "Add MCP server";
    public bool IsListActive => _listDetail.IsList;
    public bool ShowCompactList => IsCompactLayout && IsListActive;
    public bool ShowCompactEditor => IsCompactLayout && IsEditorActive;
    public bool ShowListPane => !IsCompactLayout || IsListActive;
    public bool ShowEditorPane => !IsListActive;
    public bool ShowSelectionHint => !IsCompactLayout && IsListActive;
    public bool IsBusy => _operations.IsBusy || IsDocumentLoading;
    public bool CanStartOperation => !IsBusy;
    private bool CanNavigateServers => !_disposed;
    public bool IsDocumentLoading => _listDetail.DetailPhase == AdaptiveDetailPhase.Loading;
    public bool IsDocumentReady => _listDetail.IsNewDetail
        || _listDetail.DetailPhase == AdaptiveDetailPhase.Ready;
    public bool IsEditorReadOnly => !IsDocumentReady;
    public bool IsDiscovering => _operations.IsDiscovering;
    public bool CanCancelConnection => _operations.CanCancelConnection;
    public bool HasUnsavedChanges => HasSelectedServer && _loadedEditorRevision != _editorRevision;
    public bool ShowConnect => SelectedServer?.IsEnabled == true && !NeedsSignIn && !IsDiscovering;
    public string ConnectLabel => IsConnectionStatusSuccess ? "Reconnect" : "Connect";
    public bool NeedsSignIn => SelectedServer is { IsEnabled: true, OAuthEnabled: true } && !HasAuthorization;
    public bool IsRuntimeAvailable { get; private set; }
    public string StatusText => _operations.StatusText;
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);
    public McpStatusKind StatusKind => _operations.StatusKind;
    public bool IsStatusSuccess => StatusKind == McpStatusKind.Success;
    public bool IsStatusWarning => StatusKind == McpStatusKind.Warning;
    public bool IsStatusError => StatusKind == McpStatusKind.Error;
    public bool IsConnectionStatusSuccess => ConnectionStatusKind == McpConnectionStatusKind.Connected;
    public bool IsConnectionStatusError => ConnectionStatusKind == McpConnectionStatusKind.Error;
    public bool HasConnectionStatusDetail => !string.IsNullOrWhiteSpace(ConnectionStatusDetail);
    public IAsyncRelayCommand SaveCommand => _operations.SaveCommand;
    public IAsyncRelayCommand DeleteCommand => _operations.DeleteCommand;
    public IAsyncRelayCommand ImportCommonConfigurationsCommand => _operations.ImportCommonConfigurationsCommand;
    public IAsyncRelayCommand DiscoverToolsCommand => _operations.DiscoverToolsCommand;
    public IRelayCommand CancelDiscoveryCommand => _operations.CancelDiscoveryCommand;
    public IAsyncRelayCommand DisconnectMcpServerCommand => _operations.DisconnectMcpServerCommand;
    public IAsyncRelayCommand ReconnectMcpServerCommand => _operations.ReconnectMcpServerCommand;
    public IAsyncRelayCommand AuthorizeMcpServerCommand => _operations.AuthorizeMcpServerCommand;
    public IAsyncRelayCommand DisconnectMcpServerOAuthCommand => _operations.DisconnectMcpServerOAuthCommand;

    public ConfiguredMcpServerRecord? SelectedServer
    {
        get => _listDetail.SelectedItem;
        set
        {
            if (_listDetail.IsReconcilingItems || ReferenceEquals(value, SelectedServer))
            {
                return;
            }

            if (value is null)
            {
                _operations.CancelForNavigation();
                _listDetail.ShowList();
            }
            else
            {
                ActivateServer(value);
            }
        }
    }

    public bool IsCompactLayout
    {
        get => _listDetail.Layout == AdaptiveListDetailLayout.Compact;
        set => _listDetail.SetLayout(value
            ? AdaptiveListDetailLayout.Compact
            : AdaptiveListDetailLayout.Wide);
    }

    public bool IsEditorActive => !_listDetail.IsList;

    internal AdaptiveListDetailRoute Route => _listDetail.Route;

    internal AdaptiveListDetailLayout Layout => _listDetail.Layout;

    internal AdaptiveDetailPhase DetailPhase => _listDetail.DetailPhase;

    internal long IntentRevision => _listDetail.IntentRevision;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _editorText = string.Empty;

    [ObservableProperty]
    private bool _isConfigurationExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowConnect))]
    private bool _hasAuthorization;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnectionStatusSuccess))]
    [NotifyPropertyChangedFor(nameof(ConnectLabel))]
    [NotifyPropertyChangedFor(nameof(IsConnectionStatusError))]
    private McpConnectionStatusKind _connectionStatusKind = McpConnectionStatusKind.Idle;

    [ObservableProperty]
    private string _connectionStatusText = "Configured but not connected yet.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectionStatusDetail))]
    private string _connectionStatusDetail = string.Empty;

    [ObservableProperty]
    private string _connectionDiagnosticsText = string.Empty;

    partial void OnNameChanged(string value) => TrackEditorChange();

    partial void OnEditorTextChanged(string value) => TrackEditorChange();

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void CreateServer()
    {
        _operations.CancelForNavigation();
        _listDetail.ShowNewDetail();
        ApplyEditorDocument(string.Empty, McpConfigurationDocument.CreateLocalTemplate(), null);
        IsConfigurationExpanded = true;
        _operations.ClearStatus();
    }

    [RelayCommand(CanExecute = nameof(CanNavigateServers))]
    private void BackToServerList()
    {
        _operations.CancelForNavigation();
        _listDetail.ShowList();
        _operations.ClearStatus();
    }

    public void ActivateServer(ConfiguredMcpServerRecord server)
    {
        if (!CanNavigateServers)
        {
            return;
        }

        if (_listDetail.IsExistingDetail && ReferenceEquals(SelectedServer, server))
        {
            return;
        }

        _operations.CancelForNavigation();
        _operations.ClearStatus();
        _listDetail.ShowExistingDetail(server);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void LoadLocalTemplate() => LoadTemplate(McpConfigurationDocument.CreateLocalTemplate(), "Loaded local MCP template.");

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void LoadRemoteTemplate() => LoadTemplate(McpConfigurationDocument.CreateRemoteTemplate(), "Loaded remote MCP template.");

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Format()
    {
        try
        {
            EditorText = McpConfigurationDocument.Format(EditorText);
            _operations.PresentStatus("MCP configuration formatted.", McpStatusKind.Success, autoClear: true);
        }
        catch (Exception ex)
        {
            _operations.PresentStatus(ex.Message, McpStatusKind.Error);
        }
    }

    public Task ImportConfigurationFileAsync(string filePath) => _operations.ImportFileAsync(filePath);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCancellation.Cancel();
        _gateway.ServersChanged -= OnServersChanged;
        _gateway.StatusChanged -= OnConnectionStatusChanged;
        if (_ownerAvailability is not null)
        {
            _ownerAvailability.OwnerStreamAvailabilityChanged -= OnOwnerStreamAvailabilityChanged;
        }
        _operations.PropertyChanged -= OnOperationsPropertyChanged;
        _listDetail.PropertyChanged -= OnListDetailPropertyChanged;
        _runtimeRefresh.Dispose();
        _listDetail.Dispose();
        _requests.Dispose();
        _operations.Dispose();
        _lifetimeCancellation.Dispose();
    }

    internal async Task ReloadServersAsync(
        string? selectServerId,
        CancellationToken cancellationToken,
        bool loadSelectedDocument = true,
        long? expectedIntentRevision = null)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeCancellation.Token);
        var request = _requests.Begin(ListRefreshChannel, linkedCancellation.Token);
        try
        {
            var servers = await _gateway.ListAsync(request.CancellationToken)
                .WaitAsync(request.CancellationToken);
            Task documentLoad = Task.CompletedTask;
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_disposed || !_requests.IsCurrent(request))
                {
                    return;
                }

                var previousSuppression = _suppressDocumentLoad;
                _suppressDocumentLoad = !loadSelectedDocument;
                try
                {
                    _listDetail.Reconcile(servers);
                    if (selectServerId is not null
                        && expectedIntentRevision is { } intentRevision
                        && _listDetail.IsNewDetail)
                    {
                        _listDetail.TryShowCreatedDetail(selectServerId, intentRevision);
                    }
                }
                finally
                {
                    _suppressDocumentLoad = previousSuppression;
                }
                documentLoad = _currentDocumentLoad;
                _operations.NotifyContextChanged();
            }).ConfigureAwait(false);
            await documentLoad.WaitAsync(request.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    internal void RefreshConnectionStatus(ConfiguredMcpServerRecord? server)
    {
        if (server is null)
        {
            _requests.Invalidate(ConnectionStatusChannel);
            ConnectionStatusKind = McpConnectionStatusKind.Idle;
            ConnectionStatusText = string.Empty;
            ConnectionStatusDetail = string.Empty;
            ConnectionDiagnosticsText = string.Empty;
            HasAuthorization = false;
            _currentConnectionStatusLoad = Task.CompletedTask;
            return;
        }

        if (_listDetail.IsExistingDetail && string.Equals(SelectedServer?.ServerId, server.ServerId, StringComparison.OrdinalIgnoreCase))
        {
            _currentConnectionStatusLoad = RefreshConnectionStatusAsync(server);
        }
    }

    private async Task RefreshConnectionStatusAsync(ConfiguredMcpServerRecord server)
    {
        var request = _requests.Begin(ConnectionStatusChannel, _lifetimeCancellation.Token);
        try
        {
            var presentation = await _gateway.GetPresentationAsync(server, request.CancellationToken)
                .WaitAsync(request.CancellationToken);
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_requests.IsCurrent(request)
                    && _listDetail.IsExistingDetail
                    && string.Equals(
                        SelectedServer?.ServerId,
                        server.ServerId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    ApplyPresentation(presentation);
                }
            });
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_requests.IsCurrent(request)
                    && _listDetail.IsExistingDetail
                    && string.Equals(
                        SelectedServer?.ServerId,
                        server.ServerId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    ConnectionStatusKind = McpConnectionStatusKind.Error;
                    ConnectionStatusText = ex.Message;
                    ConnectionStatusDetail = string.Empty;
                    ConnectionDiagnosticsText = string.Empty;
                }
            });
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    internal void ApplyConnectionResult(McpConnectionPresentation presentation)
    {
        if (!string.Equals(SelectedServer?.ServerId, presentation.Status.ServerId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _requests.Invalidate(ConnectionStatusChannel);
        ApplyPresentation(presentation);
    }

    private void ApplyPresentation(McpConnectionPresentation presentation)
    {
        ConnectionStatusKind = presentation.Status.Kind;
        ConnectionStatusText = presentation.Status.Message;
        ConnectionStatusDetail = presentation.Detail;
        ConnectionDiagnosticsText = presentation.Diagnostics;
        HasAuthorization = presentation.HasAuthorization;
    }

    internal McpEditorSnapshot CaptureEditorSnapshot() => new(
        SelectedServer,
        Name,
        EditorText,
        IntentRevision,
        _editorRevision);

    internal bool HasEditorChangedSince(long revision) => _editorRevision != revision;

    internal void ApplySavedDocument(ParsedMcpServerConfiguration parsed, string editorDocument)
        => ApplyEditorDocument(parsed.Server.Name, editorDocument, parsed.Server.ServerId);

    internal Task CurrentDocumentLoad => _currentDocumentLoad;

    internal Task CurrentConnectionStatusLoad => _currentConnectionStatusLoad;

    internal bool IsDisposed => _disposed;

    internal Task RunOnUiAsync(Action action) => _uiDispatcher.InvokeAsync(() =>
    {
        if (!_disposed)
        {
            action();
        }
    });

    private void LoadTemplate(string template, string status)
    {
        EditorText = template;
        _operations.PresentStatus(status, McpStatusKind.Success, autoClear: true);
    }

    private bool CanEdit() => !IsBusy;

    private void TrackEditorChange()
    {
        if (!_suppressEditorTracking)
        {
            _editorRevision++;
            NotifyEditorChanged();
        }
    }

    private void ApplyEditorDocument(string name, string text, string? serverId)
    {
        _suppressEditorTracking = true;
        try
        {
            Name = name;
            EditorText = text;
        }
        finally
        {
            _suppressEditorTracking = false;
        }

        _loadedDocumentServerId = serverId;
        _loadedEditorRevision = _editorRevision;
        NotifyEditorChanged();
    }

    private void NotifyEditorChanged()
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        _operations.NotifyContextChanged();
    }

    private void OnServersChanged() => RunOnUiThread(() =>
    {
        _runtimeRefreshPending = true;
        StartPendingRuntimeRefresh();
    });

    private void OnConnectionStatusChanged() => RunOnUiThread(() =>
    {
        _statusRefreshPending = true;
        StartPendingRuntimeRefresh();
    });

    private void OnOwnerStreamAvailabilityChanged(bool available)
        => RunOnUiThread(() =>
        {
            if (IsRuntimeAvailable != available)
            {
                IsRuntimeAvailable = available;
                OnPropertyChanged(nameof(IsRuntimeAvailable));
            }
        });

    private void OnOperationsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IsBusy):
                NotifyEditorAvailability();
                StartPendingRuntimeRefresh();
                break;
            case nameof(StatusText):
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(HasStatus));
                break;
            case nameof(StatusKind):
                OnPropertyChanged(nameof(StatusKind));
                OnPropertyChanged(nameof(IsStatusSuccess));
                OnPropertyChanged(nameof(IsStatusWarning));
                OnPropertyChanged(nameof(IsStatusError));
                break;
        }
    }

    private void NotifyEditorAvailability()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanStartOperation));
        OnPropertyChanged(nameof(IsDiscovering));
        OnPropertyChanged(nameof(CanCancelConnection));
        OnPropertyChanged(nameof(ShowConnect));
        CreateServerCommand.NotifyCanExecuteChanged();
        LoadLocalTemplateCommand.NotifyCanExecuteChanged();
        LoadRemoteTemplateCommand.NotifyCanExecuteChanged();
        FormatCommand.NotifyCanExecuteChanged();
    }

    private void NotifyLayout()
    {
        OnPropertyChanged(nameof(IsListActive));
        OnPropertyChanged(nameof(ShowCompactList));
        OnPropertyChanged(nameof(ShowCompactEditor));
        OnPropertyChanged(nameof(ShowListPane));
        OnPropertyChanged(nameof(ShowEditorPane));
        OnPropertyChanged(nameof(ShowSelectionHint));
    }

    internal bool IsCurrentIntent(McpEditorSnapshot snapshot)
        => !_disposed && snapshot.IntentRevision == IntentRevision;

    internal void DiscardPendingServerRefresh()
    {
        _runtimeRefreshPending = false;
        _runtimeRefresh.DiscardPending();
        _requests.Invalidate(ListRefreshChannel);
    }

    private void OnListDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_listDetail.IsExistingDetail)
        {
            _currentDocumentLoad = Task.CompletedTask;
        }
        if (e.PropertyName == nameof(KeyedAdaptiveListDetailState<string, ConfiguredMcpServerRecord>.SelectedItem))
        {
            OnPropertyChanged(nameof(SelectedServer));
            OnPropertyChanged(nameof(HasSelectedServer));
            OnPropertyChanged(nameof(DetailTitle));
            OnPropertyChanged(nameof(NeedsSignIn));
            OnPropertyChanged(nameof(ShowConnect));
            if (_listDetail.IsExistingDetail && SelectedServer is { } selected)
            {
                var sameServer = string.Equals(_loadedDocumentServerId, selected.ServerId, StringComparison.OrdinalIgnoreCase);
                if (!sameServer)
                {
                    if (_suppressDocumentLoad)
                    {
                        _loadedDocumentServerId = selected.ServerId;
                    }
                    else
                    {
                        IsConfigurationExpanded = false;
                        ApplyEditorDocument(selected.Name, string.Empty, null);
                    }
                    RefreshConnectionStatus(null);
                    ConnectionStatusText = "Checking connection status…";
                }
                RefreshConnectionStatus(selected);
                if (_suppressDocumentLoad)
                {
                    var ticket = _listDetail.BeginDetailLoad(_lifetimeCancellation.Token);
                    _listDetail.TrySetDetailReady(ticket);
                    _currentDocumentLoad = Task.CompletedTask;
                }
                else if (!sameServer || !HasUnsavedChanges)
                {
                    _currentDocumentLoad = LoadSelectedServerAsync(selected, _lifetimeCancellation.Token);
                }
            }
            else if (_listDetail.IsList)
            {
                ApplyEditorDocument(string.Empty, string.Empty, null);
                RefreshConnectionStatus(null);
            }
        }

        if (e.PropertyName is nameof(_listDetail.Route) or nameof(_listDetail.Layout))
        {
            OnPropertyChanged(nameof(IsNewServer));
            OnPropertyChanged(nameof(IsCompactLayout));
            OnPropertyChanged(nameof(IsEditorActive));
            NotifyLayout();
        }
        if (e.PropertyName is nameof(_listDetail.Route) or nameof(_listDetail.DetailPhase) or nameof(_listDetail.SelectedItem))
        {
            OnPropertyChanged(nameof(IsDocumentLoading));
            OnPropertyChanged(nameof(IsDocumentReady));
            OnPropertyChanged(nameof(IsEditorReadOnly));
            NotifyEditorAvailability();
            _operations.NotifyContextChanged();
        }
    }

    private void RunOnUiThread(Action action)
    {
        _ = RunOnUiAsync(action);
    }

    private void ReportRuntimeRefreshFailure(Exception exception)
        => RunOnUiThread(() => _operations.PresentStatus(exception.Message, McpStatusKind.Error));

    private void StartPendingRuntimeRefresh()
    {
        if (_disposed || _operations.IsBusy)
        {
            return;
        }

        if (_statusRefreshPending)
        {
            _statusRefreshPending = false;
            RefreshConnectionStatus(SelectedServer);
        }
        if (_runtimeRefreshPending)
        {
            _runtimeRefreshPending = false;
            _ = _runtimeRefresh.MarkDirty();
        }
    }
}

public enum McpStatusKind
{
    None = 0,
    Success,
    Warning,
    Error,
}

internal sealed record McpEditorSnapshot(
    ConfiguredMcpServerRecord? ExistingServer,
    string Name,
    string EditorText,
    long IntentRevision,
    long Revision);
