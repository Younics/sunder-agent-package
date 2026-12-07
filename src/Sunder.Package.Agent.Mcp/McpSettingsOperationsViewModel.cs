using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Mcp.Services;

namespace Sunder.Package.Agent.Mcp;

internal sealed partial class McpSettingsOperationsViewModel(
    AgentMcpSettingsViewModel host, IMcpManagementGateway gateway, McpSettingsJobs jobs) : ObservableObject
{
    private string _draftId = Guid.NewGuid().ToString("N");
    private string Group => McpSettingsJobs.ServerGroup(host.SelectedServer?.ServerId ?? _draftId);
    public bool IsBusy => jobs.IsActive(Group);
    public bool IsDiscovering => jobs.IsConnecting(Group);
    public bool CanCancelConnection => IsDiscovering && jobs.CanCancel(Group);
    public bool CanImport => !jobs.IsActive(McpSettingsJobs.ImportGroup);

    internal void NewDraft() => _draftId = Guid.NewGuid().ToString("N");

    [RelayCommand(CanExecute = nameof(CanSave), AllowConcurrentExecutions = true)]
    private async Task SaveAsync()
    {
        if (!CanSave()) return;
        var snapshot = host.CaptureEditorSnapshot();
        var group = Group;
        McpEditorSecretMask.Submission? submitted = null;
        try
        {
            host.ClearNotice();
            var parsed = McpConfigurationDocument.Parse(snapshot.ExistingServer?.ServerId ?? _draftId,
                McpServerName.Normalize(snapshot.Name), snapshot.EditorText, snapshot.ExistingServer);
            host.ValidateSecretEntries(parsed);
            submitted = host.PendingSubmission = new(snapshot.EditorText, parsed);
            var saved = await jobs.RunAsync(group, $"Save MCP server: {parsed.Server.DisplayName}", false, false,
                ctx => gateway.SaveAsync(parsed, ctx.CancellationToken));
            await host.RunOnUiAsync(() => host.AcceptSaved(snapshot, submitted, saved));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await host.RunOnUiAsync(() =>
            {
                if (host.IsCurrentIntent(snapshot)) host.PresentNotice(ex.Message, McpStatusKind.Error);
            });
        }
        finally
        {
            await host.RunOnUiAsync(() =>
            {
                if (ReferenceEquals(host.PendingSubmission, submitted)) host.PendingSubmission = null;
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanDelete), AllowConcurrentExecutions = true)]
    private async Task DeleteAsync()
    {
        if (!CanDelete() || host.SelectedServer is not { } row) return;
        try
        {
            await jobs.RunAsync(Group, $"Delete MCP server: {row.DisplayName}", false, false, async ctx =>
            {
                await gateway.DeleteAsync(row.ServerId, ctx.CancellationToken);
                return true;
            });
            await host.RefreshCatalogAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await ReportErrorAsync(row.ServerId, ex); }
    }

    [RelayCommand(CanExecute = nameof(CanImport))]
    private Task ImportCommonConfigurationsAsync()
        => ImportAsync(gateway.ImportCommonAsync);

    internal Task ImportFileAsync(string filePath)
        => ImportAsync(token => gateway.ImportFileAsync(filePath, token));

    private async Task ImportAsync(Func<CancellationToken, Task<McpConfigurationImportResult>> import)
    {
        if (!CanImport) return;
        try
        {
            await jobs.RunAsync(McpSettingsJobs.ImportGroup, "Import MCP servers", false, true, async ctx =>
            {
                var result = await import(ctx.CancellationToken);
                var summary = $"Imported {result.ImportedCount} MCP server(s); skipped {result.SkippedCount}.";
                if (result.Warnings.Count > 0)
                {
                    summary += $" {result.Warnings.Count} warning(s).";
                    if (result.Warnings.Any(w => w.Contains("unresolved credential reference", StringComparison.Ordinal)))
                        summary += " Enter unresolved credential references manually in Sunder.";
                }
                ctx.ReportProgress(100, summary);
                return result;
            });
            await host.RefreshCatalogAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await host.RunOnUiAsync(() => host.PresentNotice(ex.Message, McpStatusKind.Error)); }
    }

    [RelayCommand(CanExecute = nameof(CanUseServer), AllowConcurrentExecutions = true)]
    private Task DiscoverToolsAsync() => RunConnectionAsync("Connect", (server, token) => gateway.DiscoverAsync(server, false, token));

    [RelayCommand(CanExecute = nameof(CanUseServer), AllowConcurrentExecutions = true)]
    private Task ReconnectMcpServerAsync()
    {
        var reconnect = host.IsConnectionStatusSuccess;
        return RunConnectionAsync(host.ConnectLabel, (server, token) => gateway.DiscoverAsync(server, reconnect, token));
    }

    [RelayCommand(CanExecute = nameof(CanUseServer), AllowConcurrentExecutions = true)]
    private Task DisconnectMcpServerAsync() => RunConnectionAsync("Disconnect", (server, token) => gateway.DisconnectAsync(server.ServerId, token));

    [RelayCommand(CanExecute = nameof(CanUseOAuth), AllowConcurrentExecutions = true)]
    private Task AuthorizeMcpServerAsync() => RunConnectionAsync("Sign in", async (server, token) =>
    {
        await gateway.AuthorizeAsync(server, token);
        token.ThrowIfCancellationRequested();
        return await gateway.DiscoverAsync(server, true, token);
    });

    [RelayCommand(CanExecute = nameof(CanUseOAuth), AllowConcurrentExecutions = true)]
    private Task DisconnectMcpServerOAuthAsync() => RunConnectionAsync("Sign out", gateway.ClearAuthorizationAsync);

    [RelayCommand(CanExecute = nameof(CanCancelConnection))]
    private void CancelDiscovery() => jobs.Cancel(Group);

    private async Task RunConnectionAsync(string action,
        Func<ConfiguredMcpServerRecord, CancellationToken, Task<McpConnectionPresentation>> execute)
    {
        if (!CanUseServer() || host.SelectedServer is not { } row) return;
        var server = row.Server;
        try
        {
            await jobs.RunAsync(Group, $"{action}: {server.DisplayName}", true, true, async ctx =>
            {
                var presentation = await execute(server, ctx.CancellationToken);
                if (presentation.Status.Kind == McpConnectionStatusKind.Error)
                    throw new McpManagementOperationException(presentation.Status.Message);
                return presentation;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await host.RefreshCatalogAsync();
            await host.RunOnUiAsync(() => host.ReportConnectionFailure(server, ex));
            return;
        }
        // The transport can exit between the RPC response and queue completion.
        await host.RefreshCatalogAsync();
    }

    private Task ReportErrorAsync(string serverId, Exception error) => host.RunOnUiAsync(() =>
    {
        if (host.SelectedServer?.ServerId == serverId) host.PresentNotice(error.Message, McpStatusKind.Error);
    });

    private bool CanSave() => !IsBusy && host.IsDocumentReady && !string.IsNullOrWhiteSpace(host.Name);
    private bool CanDelete() => !IsBusy && host.IsDocumentReady && host.HasSelectedServer;
    private bool CanUseServer() => CanDelete() && host.SelectedServer?.IsEnabled == true && !host.HasUnsavedChanges;
    private bool CanUseOAuth() => CanUseServer() && host.SelectedServer?.Server.OAuthEnabled == true;

    internal void NotifyContextChanged()
    {
        SaveCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        ImportCommonConfigurationsCommand.NotifyCanExecuteChanged();
        DiscoverToolsCommand.NotifyCanExecuteChanged();
        ReconnectMcpServerCommand.NotifyCanExecuteChanged();
        DisconnectMcpServerCommand.NotifyCanExecuteChanged();
        AuthorizeMcpServerCommand.NotifyCanExecuteChanged();
        DisconnectMcpServerOAuthCommand.NotifyCanExecuteChanged();
        CancelDiscoveryCommand.NotifyCanExecuteChanged();
    }
}
