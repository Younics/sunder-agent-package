using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Shared.Importing;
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
    private readonly McpSettingsJobs _jobs;
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly LatestRequestCoordinator _requests = new();
    private readonly KeyedAdaptiveListDetailState<string, McpServerRow> _listDetail;
    private readonly SerializedRefreshLoop _runtimeRefresh;
    private readonly Task _initialization;
    private bool _suppressEditorTracking;
    private bool _disposed;
    private long _editorRevision;
    private long _loadedEditorRevision;
    private long _pickerRevision;
    internal McpEditorDocument? LoadedDocument { get; private set; }
    internal McpEditorSecretMask.Submission? PendingSubmission { get; set; }
    private bool _suppressDocumentLoad;
    private Task _currentDocumentLoad = Task.CompletedTask;
    private Task _currentConnectionStatusLoad = Task.CompletedTask;

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } = [];

    internal AgentMcpSettingsViewModel(IMcpManagementGateway gateway, McpSettingsJobs jobs)
        : this(gateway, jobs, PresentationDispatcher.Capture())
    {
    }

    internal AgentMcpSettingsViewModel(
        IMcpManagementGateway gateway,
        McpSettingsJobs jobs,
        IPresentationDispatcher uiDispatcher)
    {
        _gateway = gateway;
        _jobs = jobs;
        _ownerAvailability = gateway as IOwnerStreamAvailability;
        _uiDispatcher = uiDispatcher;
        _listDetail = new KeyedAdaptiveListDetailState<string, McpServerRow>(
            Servers,
            static server => server.ServerId,
            keyComparer: StringComparer.OrdinalIgnoreCase,
            selectFirstInWideLayout: false);
        _listDetail.PropertyChanged += OnListDetailPropertyChanged;
        _runtimeRefresh = new SerializedRefreshLoop(RefreshRuntimeAsync);
        _operations = new(this, gateway, jobs);
        jobs.Changed += OnJobsChanged;
        _gateway.ServersChanged += OnServersChanged;
        _gateway.StatusChanged += OnServersChanged;
        IsRuntimeAvailable = _ownerAvailability?.IsOwnerStreamAvailable ?? true;
        if (_ownerAvailability is not null)
        {
            _ownerAvailability.OwnerStreamAvailabilityChanged += OnOwnerStreamAvailabilityChanged;
        }
        _initialization = InitializeCoreAsync(_lifetimeCancellation.Token);
    }

    // A catalog read deserializes fresh arrays. A saved row only changes when a write advances its version.
    private static bool SameCatalogVersion(ConfiguredMcpServerRecord? left, ConfiguredMcpServerRecord? right)
        => left == right || left is not null && right is not null
            && left.PersistenceVersion == right.PersistenceVersion && left.UpdatedAtUtc == right.UpdatedAtUtc
            && string.Equals(left.ServerId, right.ServerId, StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<McpServerRow> Servers { get; } = [];

    internal IReadOnlyList<McpCatalogDiagnostic> CatalogDiagnostics => _gateway.Diagnostics;

    internal Task Initialization => _initialization;

    public Task InitializeAsync() => _initialization;

    private async Task InitializeCoreAsync(CancellationToken token)
    {
        try
        {
            if (!IsPaired) await _gateway.InitializeAsync(token).WaitAsync(token);
            await RefreshCatalogAsync().WaitAsync(token);
            if (CatalogDiagnostics.Count > 0)
                await RunOnUiAsync(() => PresentNotice($"{CatalogDiagnostics.Count} malformed catalog entries skipped.", McpStatusKind.Warning));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { await RunOnUiAsync(() => PresentNotice(ex.Message, McpStatusKind.Error)); }
    }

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
    public bool IsPaired => _gateway.IsPaired;
    public bool IsHostManaged => IsPaired && SelectedServer is { Server.SourceKind: not McpDraftKey.Source };
    public bool ShowHostReview => !IsPaired && SelectedServer?.Server.SourceKind == McpDraftKey.Source;
    public bool ShowDraftHelp => IsPaired && !IsHostManaged;
    public bool ShowTemplates => !IsPaired && IsNewServer;
    public bool ShowTools => !IsPaired && IsConnectionStatusSuccess;
    public bool ShowDiagnostics => !IsPaired && HasSelectedServer;
    public bool ShowManagement => HasSelectedServer && !IsHostManaged;
    public string AddLabel => IsPaired ? "Add HTTPS draft" : "Add server";
    public string SaveLabel => IsPaired ? "Save draft" : "Save";
    public string OverviewHelp => IsPaired
        ? "Check server status or prepare a disabled HTTPS draft. Review and enable it on the Host."
        : "Add a tool server, check its connection, then select it on an agent profile.";
    public bool IsNewServer => _listDetail.IsNewDetail;
    public string DetailTitle => SelectedServer?.DisplayName ?? (IsPaired ? "Add HTTPS draft" : "Add MCP server");
    public string UnsavedHelp => IsPaired ? "This draft has unsaved changes." : "Save your changes before testing the connection.";
    public bool IsListActive => _listDetail.IsList;
    public bool ShowCompactList => IsCompactLayout && IsListActive;
    public bool ShowCompactEditor => IsCompactLayout && IsEditorActive;
    public bool ShowListPane => !IsCompactLayout || IsListActive;
    public bool ShowEditorPane => !IsListActive;
    public bool ShowSelectionHint => !IsCompactLayout && IsListActive;
    public bool IsBusy => _operations.IsBusy || IsDocumentLoading;
    public bool CanImport => _operations.CanImport;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReviewing)), NotifyPropertyChangedFor(nameof(CanImport))]
    private ImportReview? _review;

    public bool IsReviewing => Review is not null;

    partial void OnReviewChanged(ImportReview? value)
        => ImportCommonConfigurationsCommand.NotifyCanExecuteChanged();
    private bool CanNavigateServers => !_disposed;
    public bool IsDocumentLoading => _listDetail.DetailPhase == AdaptiveDetailPhase.Loading;
    public bool IsDocumentReady => _listDetail.IsNewDetail
        || _listDetail.DetailPhase == AdaptiveDetailPhase.Ready;
    public bool IsEditorReadOnly => IsHostManaged || !IsDocumentReady;
    public bool IsDiscovering => _operations.IsDiscovering;
    public bool CanCancelConnection => _operations.CanCancelConnection;
    public bool HasUnsavedChanges => HasSelectedServer && _loadedEditorRevision != _editorRevision;
    public bool ShowConnect => !IsPaired && SelectedServer?.IsEnabled == true && !NeedsSignIn && !IsDiscovering;
    public string ConnectLabel => IsConnectionStatusSuccess ? "Reconnect" : "Connect";
    public bool NeedsSignIn => SelectedServer?.Server is { IsEnabled: true, OAuthEnabled: true } && !HasAuthorization;
    public bool IsRuntimeAvailable { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStatus)), NotifyPropertyChangedFor(nameof(ShowListNotice))]
    private string _statusText = string.Empty;
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);
    public bool ShowListNotice => IsListActive && HasStatus;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStatusError)), NotifyPropertyChangedFor(nameof(IsStatusWarning))]
    private McpStatusKind _statusKind;
    public bool IsStatusWarning => StatusKind == McpStatusKind.Warning;
    public bool IsStatusError => StatusKind == McpStatusKind.Error;
    public bool IsConnectionStatusSuccess => SelectedServer?.Connected == true;
    public IAsyncRelayCommand SaveCommand => _operations.SaveCommand;
    public IAsyncRelayCommand DeleteCommand => _operations.DeleteCommand;
    public IAsyncRelayCommand ImportCommonConfigurationsCommand => _operations.ImportCommonConfigurationsCommand;
    public IAsyncRelayCommand DiscoverToolsCommand => _operations.DiscoverToolsCommand;
    public IRelayCommand CancelDiscoveryCommand => _operations.CancelDiscoveryCommand;
    public IAsyncRelayCommand DisconnectMcpServerCommand => _operations.DisconnectMcpServerCommand;
    public IAsyncRelayCommand ReconnectMcpServerCommand => _operations.ReconnectMcpServerCommand;
    public IAsyncRelayCommand AuthorizeMcpServerCommand => _operations.AuthorizeMcpServerCommand;
    public IAsyncRelayCommand DisconnectMcpServerOAuthCommand => _operations.DisconnectMcpServerOAuthCommand;

    public McpServerRow? SelectedServer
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
                _ = Review?.CancelAsync();
                ClearNotice();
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
    private McpConnectionStatusKind _connectionStatusKind = McpConnectionStatusKind.Idle;

    [ObservableProperty]
    private string _connectionStatusText = string.Empty;

    [ObservableProperty]
    private string _connectionDiagnosticsText = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ToolsHeader)), NotifyPropertyChangedFor(nameof(HasTools))]
    private IReadOnlyList<string> _toolNames = [];
    public string ToolsHeader => $"Tools ({ToolNames.Count})";
    public bool HasTools => ToolNames.Count > 0;
    [ObservableProperty]
    private bool _isToolsExpanded;

    partial void OnNameChanged(string value) => TrackEditorChange();

    partial void OnEditorTextChanged(string? oldValue, string newValue)
    {
        PendingSubmission?.ApplyEdit(oldValue ?? string.Empty, newValue);
        TrackEditorChange();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void CreateServer()
    {
        _ = Review?.CancelAsync();
        _operations.NewDraft();
        _listDetail.ShowNewDetail();
        ApplyEditorDocument(string.Empty, IsPaired ? McpConfigurationDocument.CreateRemoteTemplate(enabled: false)
            : McpConfigurationDocument.CreateLocalTemplate(), null);
        IsConfigurationExpanded = true;
        ClearNotice();
    }

    [RelayCommand(CanExecute = nameof(CanNavigateServers))]
    private void BackToServerList()
    {
        _ = Review?.CancelAsync();
        _listDetail.ShowList();
        ClearNotice();
    }

    public void ActivateServer(McpServerRow server)
    {
        if (!CanNavigateServers)
        {
            return;
        }

        if (_listDetail.IsExistingDetail && ReferenceEquals(SelectedServer, server))
        {
            return;
        }

        _ = Review?.CancelAsync();
        ClearNotice();
        _listDetail.ShowExistingDetail(server);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void LoadLocalTemplate() => LoadTemplate(McpConfigurationDocument.CreateLocalTemplate());

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void LoadRemoteTemplate() => LoadTemplate(McpConfigurationDocument.CreateRemoteTemplate());

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Format()
    {
        try
        {
            EditorText = McpConfigurationDocument.Format(EditorText);
            ClearNotice();
        }
        catch (Exception ex)
        {
            PresentNotice(ex.Message, McpStatusKind.Error);
        }
    }

    public Task ImportConfigurationFileAsync(string filePath) => _operations.ImportFileAsync(filePath);

    internal async Task ImportPickedFileAsync(Func<Task<IReadOnlyList<IStorageFile>>> pick, CancellationToken lifetime,
        Func<bool>? stillAttached = null)
    {
        if (_disposed || !IsPaired || !CanImport) return;
        var intent = IntentRevision;
        var revision = ++_pickerRevision;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, lifetime);
        var token = linked.Token;
        bool Current() => !token.IsCancellationRequested && revision == _pickerRevision && intent == IntentRevision
            && CanImport && stillAttached?.Invoke() != false;
        try
        {
            if (!Current()) return;
            var files = await pick();
            try
            {
                if (!Current() || files.Count == 0) return;
                if (files.Count != 1) throw new InvalidDataException();
                await using var stream = await files[0].OpenReadAsync();
                if (!Current()) return;
                var document = await ReadPickedDocumentAsync(stream, token);
                if (Current()) await _operations.ImportDraftsAsync(document);
            }
            finally
            {
                foreach (var file in files) file.Dispose();
            }
        }
        catch (OperationCanceledException error) when (!PresentationExceptionPolicy.IsFatal(error)) { }
        catch (Exception error) when (!PresentationExceptionPolicy.IsFatal(error))
        {
            // Picker errors may include the selected file's full name or local path.
            if (Current()) PresentNotice("Choose a readable JSON or JSONC file up to 1 MiB.", McpStatusKind.Error);
        }
    }

    internal static async Task<byte[]> ReadPickedDocumentAsync(Stream stream, CancellationToken token)
    {
        const int limit = McpManagementContent.MaxImportBytes;
        var bytes = new byte[limit + 1];
        var length = 0;
        while (length <= limit)
        {
            token.ThrowIfCancellationRequested();
            var count = await stream.ReadAsync(bytes.AsMemory(length, Math.Min(64 * 1024, bytes.Length - length)), token);
            if (count == 0) break;
            length += count;
        }
        token.ThrowIfCancellationRequested();
        if (length is 0 or > limit) throw new InvalidDataException();
        return bytes[..length];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ = Review?.CancelAsync();
        _editorText = string.Empty;
        LoadedDocument = null;
        PendingSubmission = null;
        _lifetimeCancellation.Cancel();
        _gateway.ServersChanged -= OnServersChanged;
        _gateway.StatusChanged -= OnServersChanged;
        if (_ownerAvailability is not null)
        {
            _ownerAvailability.OwnerStreamAvailabilityChanged -= OnOwnerStreamAvailabilityChanged;
        }
        _jobs.Changed -= OnJobsChanged;
        _listDetail.PropertyChanged -= OnListDetailPropertyChanged;
        _runtimeRefresh.Dispose();
        _listDetail.Dispose();
        _requests.Dispose();
        _lifetimeCancellation.Dispose();
    }

    internal async Task ReloadServersAsync(CancellationToken cancellationToken)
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

                var previous = Servers.ToDictionary(row => row.ServerId, StringComparer.OrdinalIgnoreCase);
                var rows = new List<McpServerRow>(servers.Count);
                foreach (var summary in servers)
                {
                    if (!previous.TryGetValue(summary.Server.ServerId, out var row) || !SameCatalogVersion(row.Server, summary.Server))
                        row = new McpServerRow(summary.Server);
                    row.WorkerStatus = summary.Kind;
                    UpdateRow(row);
                    rows.Add(row);
                }
                _listDetail.Reconcile(rows);
                UpdateSelectedStatus();
                documentLoad = _currentDocumentLoad;
                _operations.NotifyContextChanged();
            }).ConfigureAwait(false);
            await documentLoad.WaitAsync(request.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested) { }
        finally
        {
            _requests.Complete(request);
        }
    }

    internal void RefreshConnectionStatus(ConfiguredMcpServerRecord? server)
    {
        // The paired catalog already includes live status. Native diagnostics
        // and tool discovery can contain process output and stay on the Host.
        if (IsPaired) return;
        if (server is null)
        {
            _requests.Invalidate(ConnectionStatusChannel);
            ConnectionStatusKind = McpConnectionStatusKind.Idle;
            ConnectionStatusText = string.Empty;
            ConnectionDiagnosticsText = string.Empty;
            ToolNames = [];
            IsToolsExpanded = false;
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
                    && SameCatalogVersion(SelectedServer?.Server, server)
                    && (presentation.Revision == null || presentation.Revision == McpServerRevision.Of(server)))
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
                    && SameCatalogVersion(SelectedServer?.Server, server))
                {
                    ConnectionDiagnosticsText = ex.Message;
                    ToolNames = [];
                }
            });
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    private void ApplyPresentation(McpConnectionPresentation presentation)
    {
        if (SelectedServer is not { } row) return;
        row.WorkerStatus = presentation.Status.Kind;
        UpdateRow(row);
        UpdateSelectedStatus();
        if (row.Connected)
            ToolNames = presentation.Status.ToolNames?.Order(StringComparer.Ordinal).ToArray() ?? [];
        ConnectionDiagnosticsText = presentation.Diagnostics;
        HasAuthorization = presentation.HasAuthorization;
    }

    internal McpEditorSnapshot CaptureEditorSnapshot() => new(
        LoadedDocument?.Server,
        Name,
        EditorText,
        IntentRevision,
        _editorRevision);

    internal bool HasEditorChangedSince(long revision) => _editorRevision != revision;

    internal void AcceptSaved(McpEditorSnapshot snapshot, McpEditorSecretMask.Submission submitted, McpEditorDocument document)
    {
        if (!IsCurrentIntent(snapshot)) { _ = RefreshCatalogAsync(); return; }
        var previous = Servers.FirstOrDefault(row => row.ServerId == document.Server.ServerId);
        if (previous?.PersistenceVersion > document.Server.PersistenceVersion)
        {
            EditorText = submitted.Redact(EditorText);
            SetLoadedDocument(LoadedDocument); // Purge undo history without adopting a revision that was never edited.
            _ = RefreshCatalogAsync();
            return;
        }
        var edited = HasEditorChangedSince(snapshot.Revision);
        var saved = new McpServerRow(document.Server);
        UpdateRow(saved);
        _requests.Invalidate(ListRefreshChannel);
        _suppressDocumentLoad = true;
        try
        {
            _listDetail.Reconcile(Servers.Where(row => row != previous).Append(saved).OrderBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray());
            _listDetail.TryShowCreatedDetail(saved.ServerId, snapshot.IntentRevision);
        }
        finally { _suppressDocumentLoad = false; }
        if (!edited)
        {
            ApplyEditorDocument(document.Server.Name, document.Text, document);
            IsConfigurationExpanded = false;
            ClearNotice();
        }
        else
        {
            EditorText = submitted.Redact(EditorText);
            SetLoadedDocument(document);
            PresentNotice("New edits remain unsaved.", McpStatusKind.Warning);
        }

        // The cancelled read may have been the only notification of another
        // device's changes. The save response describes just this one server.
        _ = RefreshCatalogAsync();
    }

    internal void ValidateSecretEntries(ParsedMcpServerConfiguration parsed)
    {
        if (!parsed.Server.IsEnabled) return;
        RequireValues(parsed.Server.HeaderNames, parsed.Headers, LoadedDocument?.SavedHeaders);
        RequireValues(parsed.Server.EnvironmentVariableNames, parsed.EnvironmentVariables, LoadedDocument?.SavedEnvironment);
        static void RequireValues(string[] names, IReadOnlyDictionary<string, string> replacements, string[]? saved)
        {
            foreach (var name in names)
                if (!replacements.ContainsKey(name) && saved?.Contains(name, StringComparer.OrdinalIgnoreCase) != true)
                    throw new McpManagementOperationException($"Enter a value for '{name}' or remove the entry.");
        }
    }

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

    private void LoadTemplate(string template)
    {
        EditorText = template;
        ClearNotice();
    }

    private bool CanEdit() => !_disposed;

    private void TrackEditorChange()
    {
        if (!_suppressEditorTracking)
        {
            _editorRevision++;
            NotifyEditorChanged();
        }
    }

    private void ApplyEditorDocument(string name, string text, McpEditorDocument? document)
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

        SetLoadedDocument(document);
        _loadedEditorRevision = _editorRevision;
        NotifyEditorChanged();
    }

    private void NotifyEditorChanged()
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        _operations.NotifyContextChanged();
    }

    private void SetLoadedDocument(McpEditorDocument? document)
    {
        LoadedDocument = document;
        OnPropertyChanged(nameof(LoadedDocument));
    }

    internal Task RefreshCatalogAsync() => _runtimeRefresh.MarkDirty();
    private void OnServersChanged() => _ = RefreshCatalogAsync();

    private async Task RefreshRuntimeAsync(CancellationToken token)
    {
        try
        {
            await ReloadServersAsync(token).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                if (!token.IsCancellationRequested && IsRuntimeAvailable)
                    RefreshConnectionStatus(SelectedServer?.Server);
            }).ConfigureAwait(false);
            await _currentConnectionStatusLoad.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            await RunOnUiAsync(() => PresentNotice(error.Message, McpStatusKind.Error)).ConfigureAwait(false);
        }
    }

    private void UpdateRow(McpServerRow row) => row.Update(IsRuntimeAvailable, _jobs.IsConnecting(McpSettingsJobs.ServerGroup(row.ServerId)));

    private void UpdateSelectedStatus()
    {
        var row = SelectedServer;
        var wasConnected = ConnectionStatusText == "Connected";
        ConnectionStatusText = row?.Status ?? string.Empty;
        ConnectionStatusKind = row?.WorkerStatus ?? McpConnectionStatusKind.Idle;
        if (row?.Connected != true) ToolNames = [];
        else if (!wasConnected) IsToolsExpanded = true;
        OnPropertyChanged(nameof(IsConnectionStatusSuccess));
        OnPropertyChanged(nameof(ShowTools));
        OnPropertyChanged(nameof(ConnectLabel));
    }

    private void OnJobsChanged() => RunOnUiThread(() =>
    {
        foreach (var row in Servers) UpdateRow(row);
        UpdateSelectedStatus();
        NotifyEditorAvailability();
        _operations.NotifyContextChanged();
    });

    private void OnOwnerStreamAvailabilityChanged(bool available)
        => RunOnUiThread(() =>
        {
            if (IsRuntimeAvailable != available)
            {
                IsRuntimeAvailable = available;
                OnPropertyChanged(nameof(IsRuntimeAvailable));
                if (!available)
                {
                    _runtimeRefresh.DiscardPending();
                    _requests.Invalidate(ListRefreshChannel);
                    RefreshConnectionStatus(null);
                }
                foreach (var row in Servers)
                {
                    row.WorkerStatus = McpConnectionStatusKind.Idle;
                    UpdateRow(row);
                }
                UpdateSelectedStatus();
                if (available) OnServersChanged();
            }
        });

    internal void ReportConnectionFailure(ConfiguredMcpServerRecord server, Exception error)
    {
        if (SameCatalogVersion(SelectedServer?.Server, server))
        {
            if (ConnectionStatusKind != McpConnectionStatusKind.Error || string.IsNullOrWhiteSpace(ConnectionDiagnosticsText))
                ConnectionDiagnosticsText = error.Message;
        }
    }

    internal void ClearNotice() => PresentNotice(string.Empty, McpStatusKind.None);
    internal void PresentNotice(string message, McpStatusKind kind) { StatusText = message; StatusKind = kind; }

    private void NotifyEditorAvailability()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanImport));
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
        OnPropertyChanged(nameof(ShowListNotice));
        OnPropertyChanged(nameof(ShowCompactList));
        OnPropertyChanged(nameof(ShowCompactEditor));
        OnPropertyChanged(nameof(ShowListPane));
        OnPropertyChanged(nameof(ShowEditorPane));
        OnPropertyChanged(nameof(ShowSelectionHint));
    }

    internal bool IsCurrentIntent(McpEditorSnapshot snapshot)
        => !_disposed && snapshot.IntentRevision == IntentRevision;

    private void OnListDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_listDetail.IsExistingDetail)
        {
            _currentDocumentLoad = Task.CompletedTask;
        }
        if (e.PropertyName == nameof(_listDetail.SelectedItem))
        {
            OnPropertyChanged(nameof(SelectedServer));
            OnPropertyChanged(nameof(HasSelectedServer));
            OnPropertyChanged(nameof(IsHostManaged));
            OnPropertyChanged(nameof(ShowHostReview));
            OnPropertyChanged(nameof(ShowDraftHelp));
            OnPropertyChanged(nameof(ShowManagement));
            OnPropertyChanged(nameof(ShowDiagnostics));
            OnPropertyChanged(nameof(DetailTitle));
            OnPropertyChanged(nameof(NeedsSignIn));
            OnPropertyChanged(nameof(ShowConnect));
            if (_listDetail.IsExistingDetail && SelectedServer is { } selected)
            {
                var sameServer = string.Equals(LoadedDocument?.Server.ServerId, selected.ServerId, StringComparison.OrdinalIgnoreCase);
                if (!sameServer && !_suppressDocumentLoad)
                {
                    IsConfigurationExpanded = false;
                    ApplyEditorDocument(selected.Server.Name, string.Empty, null);
                }
                if (!SameCatalogVersion(LoadedDocument?.Server, selected.Server)) RefreshConnectionStatus(null);
                UpdateSelectedStatus();
                if (IsRuntimeAvailable) RefreshConnectionStatus(selected.Server);
                if (_suppressDocumentLoad)
                {
                    var ticket = _listDetail.BeginDetailLoad(_lifetimeCancellation.Token);
                    _listDetail.TrySetDetailReady(ticket);
                    _currentDocumentLoad = Task.CompletedTask;
                }
                else if (IsHostManaged || !sameServer || !HasUnsavedChanges)
                {
                    _currentDocumentLoad = LoadSelectedServerAsync(selected.Server, _lifetimeCancellation.Token);
                }
                else if (IsPaired && !SameCatalogVersion(LoadedDocument?.Server, selected.Server) && PendingSubmission is null)
                {
                    PresentNotice("This draft changed on another device. Copy your edits and reopen the server.", McpStatusKind.Warning);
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
            OnPropertyChanged(nameof(ShowTemplates));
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
