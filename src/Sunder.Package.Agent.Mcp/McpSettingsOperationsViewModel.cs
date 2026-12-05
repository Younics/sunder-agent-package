using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.Mcp;

internal sealed partial class McpSettingsOperationsViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan StatusDisplayDuration = TimeSpan.FromSeconds(3);
    private readonly AgentMcpSettingsViewModel _host;
    private readonly IMcpManagementGateway _gateway;
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly OperationState _operation = new();
    private readonly TimedStatusController _statusTimer;
    private CancellationTokenSource? _cancellation;
    private OperationGeneration _generation;
    private McpSettingsOperationKind _kind;
    private bool _disposed;

    public McpSettingsOperationsViewModel(
        AgentMcpSettingsViewModel host,
        IMcpManagementGateway gateway,
        IPresentationDispatcher uiDispatcher)
    {
        _host = host;
        _gateway = gateway;
        _uiDispatcher = uiDispatcher;
        _statusTimer = new TimedStatusController(dispatcher: uiDispatcher);
        _operation.PropertyChanged += OnOperationPropertyChanged;
    }

    public bool IsBusy => _operation.IsBusy;
    public bool IsDiscovering => IsBusy && _kind == McpSettingsOperationKind.Discovery;
    public bool CanCancelConnection => IsBusy && _kind is McpSettingsOperationKind.Discovery or McpSettingsOperationKind.OAuth;
    public string StatusText => _operation.Message;
    public McpStatusKind StatusKind => _operation.Severity switch
    {
        OperationSeverity.Success => McpStatusKind.Success,
        OperationSeverity.Warning => McpStatusKind.Warning,
        OperationSeverity.Error => McpStatusKind.Error,
        _ => McpStatusKind.None,
    };

    public async Task InitializeAsync()
    {
        if (!TryBegin(McpSettingsOperationKind.Import, "Loading MCP servers...", false, out var operation, out var cancellation))
        {
            return;
        }

        try
        {
            await _gateway.InitializeAsync(cancellation.Token)
                .WaitAsync(cancellation.Token);
            await _host.ReloadServersAsync(null, cancellation.Token);
            await RunOnUiAsync(() =>
            {
                var diagnosticCount = _host.CatalogDiagnostics.Count;
                Complete(operation,
                    diagnosticCount > 0
                        ? $"Loaded MCP servers with {diagnosticCount} malformed catalog {(diagnosticCount == 1 ? "entry" : "entries")} skipped."
                        : string.Empty,
                    diagnosticCount > 0 ? OperationSeverity.Warning : OperationSeverity.None);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await CompleteOnUiAsync(operation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await CompleteOnUiAsync(operation, ex.Message, OperationSeverity.Error).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave()
            || !TryBegin(McpSettingsOperationKind.Save, "Saving MCP server...", false, out var operation, out var cancellation))
        {
            return;
        }

        try
        {
            var snapshot = _host.CaptureEditorSnapshot();
            var existing = snapshot.ExistingServer;
            var parsed = McpConfigurationDocument.Parse(
                existing?.ServerId ?? Guid.NewGuid().ToString("N"),
                McpServerName.Normalize(snapshot.Name),
                snapshot.EditorText,
                existing);
            var savedDocument = await _gateway.SaveAsync(parsed, cancellation.Token).WaitAsync(cancellation.Token);
            _host.DiscardPendingServerRefresh();
            await _host.ReloadServersAsync(
                parsed.Server.ServerId,
                cancellation.Token,
                loadSelectedDocument: false,
                expectedIntentRevision: snapshot.IntentRevision);
            await RunOnUiAsync(() =>
            {
                if (!_host.IsCurrentIntent(snapshot))
                {
                    Complete(operation);
                    return;
                }

                var editedDuringSave = _host.HasEditorChangedSince(snapshot.Revision);
                if (!editedDuringSave)
                {
                    _host.ApplySavedDocument(parsed, savedDocument);
                    _host.IsConfigurationExpanded = false;
                }

                var message = existing is null
                    ? $"Created MCP server '{parsed.Server.DisplayName}'."
                    : $"Saved MCP server '{parsed.Server.DisplayName}'.";
                if (editedDuringSave)
                {
                    message += " New edits remain unsaved.";
                }

                Complete(operation, message, OperationSeverity.Success, autoClear: !editedDuringSave);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await CompleteOnUiAsync(
                operation,
                "MCP server save canceled.",
                OperationSeverity.Warning,
                autoClear: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await CompleteOnUiAsync(operation, ex.Message, OperationSeverity.Error).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (_host.SelectedServer is not { } server
            || !TryBegin(McpSettingsOperationKind.Save, $"Deleting MCP server '{server.DisplayName}'...", false, out var operation, out var cancellation))
        {
            return;
        }

        var snapshot = _host.CaptureEditorSnapshot();
        try
        {
            await _gateway.DeleteAsync(server.ServerId, cancellation.Token).WaitAsync(cancellation.Token);
            _host.DiscardPendingServerRefresh();
            await _host.ReloadServersAsync(null, cancellation.Token);
            await RunOnUiAsync(() =>
            {
                if (!_host.IsCurrentIntent(snapshot))
                {
                    Complete(operation);
                    return;
                }

                Complete(operation, $"Deleted MCP server '{server.DisplayName}'.", OperationSeverity.Success, autoClear: true);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await CompleteOnUiAsync(operation, ex.Message, OperationSeverity.Error).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task ImportCommonConfigurationsAsync()
        => RunImportAsync("Importing common MCP configurations...", token => _gateway.ImportCommonAsync(token));

    public Task ImportFileAsync(string filePath)
        => RunImportAsync("Importing MCP configuration file...", token => _gateway.ImportFileAsync(filePath, token));

    [RelayCommand(CanExecute = nameof(CanUseServer))]
    private Task DiscoverToolsAsync() => RunDiscoveryAsync(reconnect: false);

    [RelayCommand(CanExecute = nameof(CanCancelConnection))]
    private void CancelDiscovery()
    {
        _cancellation?.Cancel();
        _operation.TryReport(_generation, "Canceling…", OperationSeverity.Warning);
    }

    [RelayCommand(CanExecute = nameof(CanUseServer))]
    private async Task DisconnectMcpServerAsync()
    {
        if (_host.SelectedServer is not { } server
            || !TryBegin(McpSettingsOperationKind.Connection, $"Disconnecting MCP server '{server.DisplayName}'...", false, out var operation, out var cancellation))
        {
            return;
        }

        try
        {
            var presentation = await _gateway.DisconnectAsync(server.ServerId, cancellation.Token);
            await RunOnUiAsync(() =>
            {
                if (_operation.IsCurrent(operation))
                {
                    _host.ApplyConnectionResult(presentation);
                    Complete(operation);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await CompleteOnUiAsync(operation, ex.Message, OperationSeverity.Error).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseServer))]
    private Task ReconnectMcpServerAsync() => RunDiscoveryAsync(reconnect: true);

    [RelayCommand(CanExecute = nameof(CanUseOAuth))]
    private Task AuthorizeMcpServerAsync() => RunOAuthAsync(clear: false);

    [RelayCommand(CanExecute = nameof(CanUseOAuth))]
    private Task DisconnectMcpServerOAuthAsync() => RunOAuthAsync(clear: true);

    public void NotifyContextChanged()
    {
        SaveCommand.NotifyCanExecuteChanged();
        ImportCommonConfigurationsCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        DiscoverToolsCommand.NotifyCanExecuteChanged();
        DisconnectMcpServerCommand.NotifyCanExecuteChanged();
        ReconnectMcpServerCommand.NotifyCanExecuteChanged();
        AuthorizeMcpServerCommand.NotifyCanExecuteChanged();
        DisconnectMcpServerOAuthCommand.NotifyCanExecuteChanged();
    }

    public void PresentStatus(string message, McpStatusKind kind, bool autoClear = false)
    {
        if (IsBusy)
        {
            return;
        }

        var severity = kind switch
        {
            McpStatusKind.Success => OperationSeverity.Success,
            McpStatusKind.Warning => OperationSeverity.Warning,
            McpStatusKind.Error => OperationSeverity.Error,
            _ => OperationSeverity.None,
        };
        _statusTimer.Cancel();
        var operation = _operation.Begin(message, severity, canCancel: false);
        _operation.TryComplete(operation, message, severity);
        if (autoClear)
        {
            _ = _statusTimer.ScheduleAsync(StatusDisplayDuration, ClearStatus);
        }
    }

    public void ClearStatus() => _operation.ClearStatus();

    public void CancelForNavigation()
    {
        if (_disposed || !IsBusy)
        {
            return;
        }

        _cancellation?.Cancel();
        _operation.CancelCurrent();
        _kind = McpSettingsOperationKind.None;
        _cancellation?.Dispose();
        _cancellation = null;
        NotifyContextChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancellation?.Cancel();
        _operation.PropertyChanged -= OnOperationPropertyChanged;
        _operation.Dispose();
        _statusTimer.Dispose();
        _cancellation?.Dispose();
    }

    private async Task RunImportAsync(string message, Func<CancellationToken, Task<McpConfigurationImportResult>> import)
    {
        if (!TryBegin(McpSettingsOperationKind.Import, message, true, out var operation, out var cancellation))
        {
            return;
        }

        try
        {
            var result = await import(cancellation.Token);
            _host.DiscardPendingServerRefresh();
            await _host.ReloadServersAsync(_host.SelectedServer?.ServerId, cancellation.Token);
            await RunOnUiAsync(() =>
            {
                var warnings = result.Warnings.Count == 0 ? string.Empty : $" {result.Warnings.Count} warning(s).";
                Complete(operation, $"Imported {result.ImportedCount} MCP server(s); skipped {result.SkippedCount}.{warnings}",
                    result.Warnings.Count == 0 ? OperationSeverity.Success : OperationSeverity.Warning,
                    autoClear: result.Warnings.Count == 0);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await CompleteOnUiAsync(
                operation,
                "MCP configuration import canceled.",
                OperationSeverity.Warning,
                autoClear: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await CompleteOnUiAsync(operation, ex.Message, OperationSeverity.Error).ConfigureAwait(false);
        }
    }

    private async Task RunDiscoveryAsync(bool reconnect)
    {
        if (!CanUseServer() || _host.SelectedServer is not { } server
            || !TryBegin(McpSettingsOperationKind.Discovery,
                $"Checking tools on '{server.DisplayName}'…",
                true, out var operation, out var cancellation))
        {
            return;
        }

        try
        {
            var presentation = await _gateway.DiscoverAsync(server, reconnect, cancellation.Token);
            await RunOnUiAsync(() =>
            {
                if (_operation.IsCurrent(operation))
                {
                    _host.ApplyConnectionResult(presentation);
                    Complete(operation);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await RunOnUiAsync(() =>
            {
                _host.RefreshConnectionStatus(server);
                Complete(operation, $"Canceled MCP discovery for '{server.DisplayName}'.", OperationSeverity.Warning, autoClear: true);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                _host.RefreshConnectionStatus(server);
                Complete(operation, ex.Message, OperationSeverity.Error);
            }).ConfigureAwait(false);
        }
    }

    private async Task RunOAuthAsync(bool clear)
    {
        if (!CanUseOAuth() || _host.SelectedServer is not { } server
            || !TryBegin(McpSettingsOperationKind.OAuth,
                clear ? $"Removing OAuth authorization for '{server.DisplayName}'..." : $"Starting browser authorization for '{server.DisplayName}'...",
                true, out var operation, out var cancellation))
        {
            return;
        }

        var signedIn = false;
        try
        {
            McpConnectionPresentation presentation;
            if (clear)
            {
                presentation = await _gateway.ClearAuthorizationAsync(server, cancellation.Token);
            }
            else
            {
                await _gateway.AuthorizeAsync(server, cancellation.Token);
                signedIn = true;
                presentation = await _gateway.DiscoverAsync(server, reconnect: true, cancellation.Token);
            }

            await RunOnUiAsync(() =>
            {
                if (!_operation.IsCurrent(operation))
                {
                    return;
                }
                _host.ApplyConnectionResult(presentation);
                if (signedIn && presentation.Status.Kind != McpConnectionStatusKind.Connected)
                {
                    Complete(operation, $"Signed in. {presentation.Status.Message}", OperationSeverity.Warning);
                }
                else
                {
                    Complete(operation, clear
                        ? $"Removed OAuth authorization for MCP server '{server.DisplayName}'."
                        : $"Signed in to '{server.DisplayName}'.", OperationSeverity.Success, autoClear: true);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await CompleteOnUiAsync(
                operation,
                signedIn ? "Signed in. Connection check canceled." : "MCP OAuth operation canceled.",
                OperationSeverity.Warning,
                autoClear: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                _host.RefreshConnectionStatus(server);
                Complete(operation, signedIn ? $"Signed in. Connection check failed: {ex.Message}" : ex.Message, OperationSeverity.Error);
            }).ConfigureAwait(false);
        }
    }

    private bool TryBegin(McpSettingsOperationKind kind, string message, bool canCancel, out OperationGeneration operation, out CancellationTokenSource cancellation)
    {
        operation = default;
        cancellation = null!;
        if (_disposed || !CanStart())
        {
            return false;
        }

        _statusTimer.Cancel();
        _kind = kind;
        operation = _operation.Begin(message, OperationSeverity.Info, canCancel);
        _generation = operation;
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(operation.CancellationToken);
        _cancellation = cancellation;
        return true;
    }

    private void Complete(OperationGeneration operation, string message = "", OperationSeverity severity = OperationSeverity.None, bool autoClear = false)
    {
        if (!_operation.TryComplete(operation, message, severity))
        {
            return;
        }

        _kind = McpSettingsOperationKind.None;
        _cancellation?.Dispose();
        _cancellation = null;
        if (autoClear && severity is OperationSeverity.Success or OperationSeverity.Warning)
        {
            _ = _statusTimer.ScheduleAsync(StatusDisplayDuration, ClearStatus);
        }
    }

    private bool CanStart() => !IsBusy && !_host.IsDocumentLoading;
    private bool CanSave() => CanStart() && _host.IsDocumentReady && !string.IsNullOrWhiteSpace(_host.Name);
    private bool CanDelete() => _host.SelectedServer is not null && CanStart();
    private bool CanUseServer() => _host.SelectedServer?.IsEnabled == true && !_host.HasUnsavedChanges && CanStart();
    private bool CanUseOAuth() => _host.SelectedServer?.OAuthEnabled == true && !_host.HasUnsavedChanges && CanStart();

    private Task CompleteOnUiAsync(
        OperationGeneration operation,
        string message = "",
        OperationSeverity severity = OperationSeverity.None,
        bool autoClear = false)
        => RunOnUiAsync(() => Complete(operation, message, severity, autoClear));

    private Task RunOnUiAsync(Action action)
        => _uiDispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                action();
            }
        });

    private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(OperationState.IsBusy):
                OnPropertyChanged(nameof(IsBusy));
                CancelDiscoveryCommand.NotifyCanExecuteChanged();
                NotifyContextChanged();
                break;
            case nameof(OperationState.Message):
                OnPropertyChanged(nameof(StatusText));
                break;
            case nameof(OperationState.Severity):
                OnPropertyChanged(nameof(StatusKind));
                break;
        }
    }
}

internal enum McpSettingsOperationKind
{
    None = 0,
    Save,
    Discovery,
    Connection,
    OAuth,
    Import,
}
