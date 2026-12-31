using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Mcp.Runtime;
using Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Shared.Importing;

namespace Sunder.Package.Agent.Mcp;

internal sealed partial class McpSettingsOperationsViewModel(
    AgentMcpSettingsViewModel host, IMcpManagementGateway gateway, McpSettingsJobs jobs) : ObservableObject
{
    private string _draftId = Guid.NewGuid().ToString("N");
    private string Group => McpSettingsJobs.ServerGroup(host.SelectedServer?.ServerId ?? _draftId);
    public bool IsBusy => jobs.IsActive(Group);
    public bool IsDiscovering => jobs.IsConnecting(Group);
    public bool CanCancelConnection => IsDiscovering && jobs.CanCancel(Group);
    public bool CanImport => !host.IsDisposed && !host.IsReviewing && !jobs.IsActive(McpSettingsJobs.ImportGroup);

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
                await gateway.DeleteReviewedAsync(row.Server, ctx.CancellationToken);
                return true;
            });
            await host.RefreshCatalogAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await ReportErrorAsync(row.ServerId, ex); }
    }

    private bool CanImportCommon() => !host.IsPaired && CanImport;

    [RelayCommand(CanExecute = nameof(CanImportCommon))]
    private Task ImportCommonConfigurationsAsync()
        => CanImportCommon() ? ScanAsync(gateway.PreviewCommonAsync) : Task.CompletedTask;

    internal Task ImportFileAsync(string filePath)
        => host.IsPaired ? Task.CompletedTask : ScanAsync(token => gateway.PreviewFileAsync(filePath, token));

    internal Task ImportDraftsAsync(byte[] document)
        => ScanAsync(token => gateway.PreviewDraftsAsync(document, token));

    private async Task ScanAsync(Func<CancellationToken, Task<ImportPreview>> scan)
    {
        if (!CanImport) return;
        var intent = host.IntentRevision;
        ImportPreview? preview = null;
        try
        {
            host.ClearNotice();
            await jobs.RunAsync(McpSettingsJobs.ImportGroup, "Find MCP servers", false, true, async ctx =>
            {
                var result = await scan(ctx.CancellationToken);
                // Keep the ID for cleanup even if the queue reports cancellation
                // after the Worker completed the scan.
                preview = result;
                ctx.ReportProgress(100, $"Found {result.Items.Count} MCP server(s); skipped {result.Skipped}.");
                return result;
            });
            await host.RunOnUiAsync(() =>
            {
                if (host.IntentRevision != intent || preview is null) return;
                if (preview.Items.Count == 0)
                {
                    host.PresentNotice(("No MCP servers were found to import. " + ImportReview.DescribeSkipped(preview)).TrimEnd(),
                        McpStatusKind.Warning);
                    return;
                }
                var missingCredentials = preview.MissingCredentials;
                host.Review = new(host.IsPaired ? "Review disabled MCP drafts" : "Review MCP servers", preview,
                    (id, indexes) => ApplyAsync(id, indexes, missingCredentials),
                    id => gateway.DiscardImportAsync(id), () => host.Review = null);
                preview = null;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await host.RunOnUiAsync(() =>
            {
                if (intent == host.IntentRevision) host.PresentNotice(ex.Message, McpStatusKind.Error);
            });
        }
        finally
        {
            if (preview is { Items.Count: > 0 })
                await ImportReview.DiscardAsync(id => gateway.DiscardImportAsync(id), preview.Id);
        }
    }

    private async Task ApplyAsync(Guid id, IReadOnlyList<int> indexes, bool missingCredentials)
    {
        var applied = false;
        try
        {
            if (host.IsDisposed) return;
            await jobs.RunAsync(McpSettingsJobs.ImportGroup, "Import MCP servers", false, true, async ctx =>
            {
                var result = await gateway.ApplyImportAsync(id, indexes, ctx.CancellationToken);
                applied = true;
                var summary = $"Imported {result.ImportedCount} MCP server(s); skipped {result.SkippedCount}.";
                if (result.Warnings.Count > 0)
                    summary += $" {result.Warnings.Count} warning(s).";
                if (missingCredentials)
                    summary += " Enter unresolved credential references manually in Sunder.";
                ctx.ReportProgress(100, summary);
                return result;
            });
            if (!host.IsDisposed) await host.RefreshCatalogAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await host.RunOnUiAsync(() => host.PresentNotice(ex.Message, McpStatusKind.Error)); }
        finally
        {
            if (!applied) await ImportReview.DiscardAsync(key => gateway.DiscardImportAsync(key), id);
        }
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

    private bool CanSave() => !IsBusy && !host.IsEditorReadOnly && !string.IsNullOrWhiteSpace(host.Name);
    private bool CanDelete() => !IsBusy && !host.IsEditorReadOnly && host.HasSelectedServer
        && (!host.IsPaired || McpServerRevision.Of(host.LoadedDocument?.Server) == McpServerRevision.Of(host.SelectedServer?.Server));
    private bool CanUseServer() => !host.IsPaired && CanDelete() && host.SelectedServer?.IsEnabled == true && !host.HasUnsavedChanges;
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
