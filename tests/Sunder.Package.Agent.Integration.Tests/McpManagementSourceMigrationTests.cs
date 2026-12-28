extern alias McpWorker;
extern alias McpApp;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using McpWorker::Sunder.Package.Agent.Mcp;
using McpWorker::Sunder.Package.Agent.Mcp.Runtime;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Protocol;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Worker;
using Xunit;
using McpAppManagementGateway = McpApp::Sunder.Package.Agent.Mcp.Runtime.IMcpManagementGateway;
using McpAppRuntimeGateway = McpApp::Sunder.Package.Agent.Mcp.Runtime.McpAppRuntimeGateway;
using McpAppManagementService = McpApp::Sunder.Generated.Packages.Younics_Ai_Agent_Mcp_Services.IManagementService;

namespace Sunder.Package.Agent.Tests;

public sealed class McpManagementSourceMigrationTests
{
    [AgentPublicSourceMigrationFact]
    public async Task ManagementSource_PreservesContractAndContentOperationsAcrossIsolatedApp()
    {
        var descriptor = CurrentPrivateRpcDescriptors.Get("younics.ai.agent.mcp.management");
        Assert.Equal("younics.ai.agent.mcp.management", descriptor.ContractId);
        await Verify();
    }

    private static async Task Verify()
    {
        using var package = RegressionTestPackageScope.Create();
        var catalog = new McpServerCatalogService(package.Context);
        var editor = new McpSettingsEditorService(catalog);
        await using var connections = new McpClientConnectionManager(NullLoggerFactory.Instance);
        var connectionService = new McpServerConnectionService(catalog, connections, oauthService: null);
        await using var configuration = new McpConfigurationCoordinator(
            new McpEcosystemConfigurationImporter(catalog),
            syncService: null);
        var oauth = new McpOAuthCoordinator(oauthService: null, connections);
        var service = new McpManagementService(catalog, editor, configuration, connectionService, oauth);
        var registration = service.CreateSunderRpcProviderRegistration();
        Assert.Equal("mcp.management", registration.ProviderId);
        using var state = new RegressionTestRpcState(workerStyleProviderBoundary: true);
        var rpc = new RegressionTestRpcClient(state, "younics.ai.agent.mcp");
        await using var receiver = new GeneratedServiceTestScope(rpc);
        state.AddGenerated("younics.ai.agent.mcp", service, registration, Noop.Instance, registration.ProviderId);
        var selected = Assert.Single((await receiver.Providers<McpAppManagementService>().ListAsync()).Providers);
        var appClient = selected.Service;
        await using var gatewayLifetime = new McpAppRuntimeGateway(
            appClient,
            package.Context.Callbacks,
            package.Context.Logging.LoggerFactory);
        McpAppManagementGateway gateway = gatewayLifetime;
        Assert.Empty(await gateway.ListAsync());
        var oversizedImport = Path.Combine(package.RootPath, "oversized-mcp.json");
        await File.WriteAllTextAsync(oversizedImport, new string('x', McpManagementContent.MaximumPayloadBytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => gateway.PreviewFileAsync(oversizedImport));
        state.FailNextResponseContentRegistration(new IOException("private MCP content failure"));
        var contentFailure = await Assert.ThrowsAsync<SunderRpcException>(() => gateway.ListAsync());
        Assert.Equal(SunderRpcErrorKind.ProviderFaulted, contentFailure.Error.Kind);
        Assert.DoesNotContain("private MCP content failure", contentFailure.Message, StringComparison.Ordinal);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.ServersChanged += () => changed.TrySetResult();
        var parsed = McpApp::Sunder.Package.Agent.Mcp.McpConfigurationDocument.Parse(
            "source-server", "source_server", """{"type":"remote","url":"https://example.com/mcp","headers":{"X-Secret":"test-only-secret"}}""");
        var saved = await gateway.SaveAsync(parsed);
        Assert.DoesNotContain("test-only-secret", saved.Text, StringComparison.Ordinal);
        Assert.Equal(["X-Secret"], saved.SavedHeaders);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var document = await gateway.LoadDocumentAsync("source-server");
        Assert.DoesNotContain("test-only-secret", document.Text, StringComparison.Ordinal);
        var missing = await Assert.ThrowsAsync<SunderRpcException>(() => gateway.LoadDocumentAsync("missing"));
        Assert.Equal("mcp.management.failed", missing.Error.Code);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.DeleteAsync("source-server", cancelled.Token));
            Assert.NotNull(await catalog.GetServerAsync("source-server"));
        }
        await gateway.DeleteAsync("source-server");
        Assert.Empty(await gateway.ListAsync());
        var configPath = Path.Combine(package.RootPath, "review.json");
        await File.WriteAllTextAsync(configPath, """
            {"mcpServers":{
              "first":{"command":"unselected-command"},
              "second":{"command":"selected-command","env":{"TOKEN":"private-value"}}
            }}
            """);
        var preview = await gateway.PreviewFileAsync(configPath);
        Assert.Equal(["first", "second"], preview.Items.Select(i => i.Name));
        Assert.DoesNotContain("private-value", System.Text.Json.JsonSerializer.Serialize(preview), StringComparison.Ordinal);
        await using var paired = new McpAppRuntimeGateway(appClient, package.Context.Logging.LoggerFactory);
        Assert.True(paired.IsPaired);
        Assert.False(gateway.IsPaired);
        await Assert.ThrowsAsync<SunderRpcException>(() => paired.ApplyImportAsync(preview.Id, [1]));
        Assert.Empty(await gateway.ListAsync());
        File.Delete(configPath);
        var result = await gateway.ApplyImportAsync(preview.Id, [1]);
        Assert.Equal(1, result.ImportedCount);
        var installed = Assert.Single(await catalog.ListServersAsync());
        Assert.Equal("second", installed.Name);
        Assert.Equal("private-value", (await catalog.GetEnvironmentVariablesAsync(installed))["TOKEN"]);
        var replay = await Assert.ThrowsAsync<SunderRpcException>(() => gateway.ApplyImportAsync(preview.Id, [0]));
        Assert.Equal("mcp.management.failed", replay.Error.Code);
        var nativeRow = Assert.Single(await paired.ListAsync()).Server;
        Assert.Equal("second", nativeRow.Name);
        Assert.Empty(nativeRow.CommandParts);
        Assert.Empty(nativeRow.EnvironmentVariableNames);
        await Assert.ThrowsAsync<SunderRpcException>(() => paired.DeleteReviewedAsync(nativeRow, default));
        var upload = """
            {"servers":{"one":{"command":"ignored"},"two":{"url":"https://example.invalid/mcp","headers":{"X-Test":"only-in-vault"}}}}
            """u8.ToArray();
        var discard = await paired.PreviewDraftsAsync(upload, default);
        Assert.Equal(1, discard.Skipped);
        Assert.Equal("two", Assert.Single(discard.Items).Name);
        await paired.DiscardImportAsync(discard.Id);
        await Assert.ThrowsAsync<SunderRpcException>(() => paired.ApplyImportAsync(discard.Id, [0]));
        var drafts = await paired.PreviewDraftsAsync(upload, default);
        Assert.Equal(1, (await paired.ApplyImportAsync(drafts.Id, [0])).ImportedCount);
        var draft = Assert.Single(await paired.ListAsync(), row => row.Server.Name == "two").Server;
        Assert.False(draft.IsEnabled);
        var redacted = await gateway.LoadDocumentAsync(draft.ServerId);
        Assert.DoesNotContain("only-in-vault", redacted.Text, StringComparison.Ordinal);
        Assert.Equal(["X-Test"], redacted.SavedHeaders);
        var edited = await paired.SaveAsync(McpApp::Sunder.Package.Agent.Mcp.McpConfigurationDocument.Parse(
            draft.ServerId, "renamed", redacted.Text, draft));
        await Assert.ThrowsAsync<SunderRpcException>(() => paired.DeleteReviewedAsync(draft, default));
        Assert.Equal("only-in-vault", (await catalog.GetHeadersAsync((await catalog.GetServerAsync(draft.ServerId))!))["X-Test"]);
        await paired.DeleteReviewedAsync(edited.Server, default);
        Assert.Equal("second", Assert.Single(await gateway.ListAsync()).Server.Name);
        var retirementObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var retirementSubscription = selected.RetirementToken.Register(() => retirementObserved.TrySetResult());
        await state.RetireAsync(service);
        // Provider drain and receiver catalog observation are different boundaries.
        // Observe the actual watch-driven invalidation rather than racing its callback.
        await retirementObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(selected.RetirementToken.IsCancellationRequested);
        var stale = await Assert.ThrowsAsync<SunderRpcException>(() => selected.EnsureCurrentAsync().AsTask());
        Assert.Equal(SunderRpcErrorKind.StaleEndpoint, stale.Error.Kind);
        var retired = await Assert.ThrowsAsync<SunderRpcException>(() => gateway.ListAsync());
        Assert.Equal(SunderRpcErrorKind.StaleEndpoint, retired.Error.Kind);
        Assert.Equal("rpc.stale-endpoint", retired.Error.Code);
    }

    private sealed class Noop : IDisposable { internal static Noop Instance { get; } = new(); public void Dispose() { } }
}
