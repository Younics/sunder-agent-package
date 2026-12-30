extern alias McpWorker;

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using McpWorker::Sunder.Package.Agent.Mcp;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Protocol;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Stacks;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class McpServerStackContributorTests
{
    [Fact]
    public async Task ExportAsync_OmitsHeaderAndEnvironmentSecretValues()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var contributor = new McpServerStackContributor(catalog, context);
            var parsed = McpConfigurationDocument.Parse(
                "server-1",
                "github",
                """
                {
                  "type": "local",
                  "enabled": true,
                  "command": ["npx", "-y", "@modelcontextprotocol/server-github"],
                  "env": {
                    "GITHUB_TOKEN": "super-secret-token"
                  },
                  "description": "Private setup note"
                }
                """);
            await catalog.SaveServerAsync(parsed.Server, parsed.Headers, parsed.EnvironmentVariables);

            var contribution = await contributor.ExportAsync(new StackExportRequest(
                [new StackExportItemSelection("server-1")]));

            var fragment = Assert.Single(contribution.Fragments);
            Assert.Equal("1.1.0", Assert.Single(contribution.PackageRequirements).MinimumVersion);
            Assert.DoesNotContain("super-secret-token", fragment.JsonPayload, StringComparison.Ordinal);
            var requiredInput = Assert.Single(fragment.RequiredInputs ?? []);
            Assert.Equal("GITHUB_TOKEN", ReadFirstSecretName(fragment.JsonPayload, "environmentVariables"));
            Assert.Contains(contribution.Warnings, warning => warning.Contains("executable command", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ImportAsync_WithSecretInput_CreatesEnabledServerAndStoresSecret()
    {
        var root = CreateTempDirectory();
        try
        {
            var sourceContext = new TestPackageContext(Path.Combine(root, "source"));
            var sourceCatalog = new McpServerCatalogService(sourceContext);
            var sourceContributor = new McpServerStackContributor(sourceCatalog, sourceContext);
            var parsed = McpConfigurationDocument.Parse(
                "server-1",
                "linear",
                """
                {
                  "type": "remote",
                  "enabled": true,
                  "url": "https://mcp.linear.app/sse",
                  "headers": {
                    "Authorization": "Bearer original-token"
                  }
                }
                """);
            await sourceCatalog.SaveServerAsync(parsed.Server, parsed.Headers, parsed.EnvironmentVariables);
            var fragment = Assert.Single((await sourceContributor.ExportAsync(new StackExportRequest(
                [new StackExportItemSelection("server-1")]))).Fragments);

            var targetContext = new TestPackageContext(Path.Combine(root, "target"));
            var targetCatalog = new McpServerCatalogService(targetContext);
            var targetContributor = new McpServerStackContributor(targetCatalog, targetContext);
            var importFragment = ToImportFragment(fragment);
            var preview = await targetContributor.PreviewImportAsync(new StackImportPreviewRequest(
                [importFragment],
                new Dictionary<string, string>(),
                new Dictionary<string, string>()));
            var action = Assert.Single(preview.Actions);
            var input = Assert.Single(preview.RequiredInputs);

            foreach (var invalid in new[]
                     {
                         importFragment with { OwnerPackageId = "sunder.package.agent.mcp" },
                         importFragment with { SchemaId = "sunder.package.agent.mcp/server" },
                          importFragment with { SchemaVersion = 0 },
                          importFragment with { SchemaVersion = 2 },
                     })
            {
                var rejectedPreview = await targetContributor.PreviewImportAsync(new StackImportPreviewRequest([invalid], new Dictionary<string, string>(), new Dictionary<string, string>()));
                Assert.Empty(rejectedPreview.Actions);
                Assert.Contains(rejectedPreview.Conflicts, conflict => conflict.Severity == StackImportConflictSeverity.Error && conflict.FragmentId == invalid.FragmentId);
                var rejected = await targetContributor.ImportAsync(new StackImportRequest([invalid], new Dictionary<string, string> { [input.InputId] = "rejected-secret" }, new Dictionary<string, string>(), [action.ActionId]));
                Assert.Empty(rejected.ImportedItems);
                Assert.Equal(StackImportOutcome.Failed, rejected.Outcome);
                Assert.NotEmpty(rejected.Warnings);
                Assert.Null(await targetCatalog.GetServerAsync("server-1"));
            }

            var result = await targetContributor.ImportAsync(new StackImportRequest(
                [importFragment],
                new Dictionary<string, string> { [input.InputId] = "Bearer imported-token" },
                new Dictionary<string, string>(),
                [action.ActionId]));

            Assert.Equal(StackImportOutcome.Completed, result.Outcome);
            var importedServer = await targetCatalog.GetServerAsync("server-1");
            Assert.NotNull(importedServer);
            Assert.True(importedServer.IsEnabled);
            var editorText = await targetCatalog.ExportServerJsonAsync("server-1");
            Assert.NotNull(editorText);
            Assert.DoesNotContain("Bearer imported-token", editorText, StringComparison.Ordinal);
            Assert.DoesNotContain("original-token", editorText, StringComparison.Ordinal);
            Assert.Equal(
                "Bearer imported-token",
                (await targetCatalog.GetHeadersAsync(importedServer))["Authorization"]);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ExportAsync_SplitsPublicAndSecretHeaders()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var contributor = new McpServerStackContributor(catalog, context);
            var parsed = McpConfigurationDocument.Parse(
                "server-1",
                "stitch",
                """
                {
                  "type": "remote",
                  "enabled": true,
                  "url": "https://stitch.googleapis.com/mcp",
                  "headers": {
                    "Accept": "application/json",
                    "X-Goog-Api-Key": "super-secret-token"
                  }
                }
                """);
            await catalog.SaveServerAsync(parsed.Server, parsed.Headers, parsed.EnvironmentVariables);

            var discovery = await contributor.ListExportItemsAsync(new StackExportDiscoveryContext("younics.ai.agent.mcp"));
            var item = Assert.Single(discovery);
            Assert.All(item.Details ?? [], detail => Assert.NotNull(detail.Sensitivity));
            Assert.Contains(item.Details ?? [], detail => detail.DetailId == "header.accept" && detail.Sensitivity == StackValueSensitivity.Public && detail.Value == "application/json");
            Assert.Contains(item.Details ?? [], detail => detail.DetailId == "header.x-goog-api-key" && detail.Sensitivity == StackValueSensitivity.Secret && detail.Value == "Value not exported");

            var contribution = await contributor.ExportAsync(new StackExportRequest(
                [new StackExportItemSelection("server-1")]));

            var fragment = Assert.Single(contribution.Fragments);
            Assert.Contains("application/json", fragment.JsonPayload, StringComparison.Ordinal);
            Assert.DoesNotContain("super-secret-token", fragment.JsonPayload, StringComparison.Ordinal);
            var requiredInput = Assert.Single(fragment.RequiredInputs ?? []);
            Assert.Contains("X-Goog-Api-Key", requiredInput.Label, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ReviewImportsOpenCodeAndClaudeServersOnlyAfterConfirmation()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var importer = new McpEcosystemConfigurationImporter(catalog);
            var configPath = Path.Combine(root, "opencode.jsonc");
            await File.WriteAllTextAsync(configPath, """
                {
                  "mcp": {
                    "higgsfield": {
                      "type": "remote",
                      "url": "https://mcp.higgsfield.ai/mcp",
                      "oauth": true,
                    }
                  },
                  "mcpServers": {
                    "meshy": {
                      "command": "npx",
                      "args": ["-y", "@meshy/mcp"],
                      "env": { "MESHY_API_KEY": "secret" }
                    }
                  }
                }
                """);

            var preview = await importer.PreviewFilesAsync([configPath], default);
            Assert.Empty(await catalog.ListServersAsync());
            Assert.Equal(["higgsfield", "meshy"], preview.Items.Select(item => item.Name));
            Assert.DoesNotContain("secret", JsonSerializer.Serialize(preview), StringComparison.Ordinal);
            var result = await importer.ApplyImportAsync(preview.Id, [0, 1], default);

            Assert.True(result.ImportedCount == 2, string.Join(Environment.NewLine, result.Warnings));
            var servers = await catalog.ListServersAsync();
            var higgsfield = Assert.Single(servers, server => server.Name == "higgsfield");
            Assert.True(higgsfield.OAuthEnabled);
            var meshy = Assert.Single(servers, server => server.Name == "meshy");
            Assert.Equal(["npx", "-y", "@meshy/mcp"], meshy.CommandParts);
            Assert.Equal("secret", (await catalog.GetEnvironmentVariablesAsync(meshy))["MESHY_API_KEY"]);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManualReviewPreservesUncheckedCredentialsAndRejectsStaleOrConflictingReplacements()
    {
        var root = CreateTempDirectory();
        try
        {
            var catalog = new McpServerCatalogService(new TestPackageContext(root));
            using var importer = new McpEcosystemConfigurationImporter(catalog);
            var original = McpConfigurationDocument.Parse("kept-id", "kept",
                """{"type":"local","command":["original"],"env":{"TOKEN":"original-secret"}}""");
            await catalog.SaveServerAsync(original.Server, original.Headers, original.EnvironmentVariables);
            var first = Path.Combine(root, "a.json");
            var second = Path.Combine(root, "b.json");
            await File.WriteAllTextAsync(first, """
                {"mcpServers":{"kept":{"command":"replacement","env":{"TOKEN":"unchecked-secret"}},
                  "new":{"command":"chosen"},"unresolved":{"type":"remote","url":"https://example.com/mcp",
                  "headers":{"Authorization":"Bearer {env:PRIVATE_KEY}"}}}}
                """);
            await File.WriteAllTextAsync(second, """{"mcpServers":{"KEPT":{"command":"other"}}}""");
            var changes = 0;
            catalog.ServersChanged += () => changes++;
            var conflict = await importer.PreviewFilesAsync([first, second], default);
            Assert.Equal(3, conflict.Items.Count);
            Assert.True(conflict.MissingCredentials);
            Assert.Equal(1, conflict.Skipped);
            var metadata = JsonSerializer.Serialize(conflict);
            Assert.DoesNotContain("PRIVATE_KEY", metadata, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", metadata, StringComparison.Ordinal);
            Assert.DoesNotContain("replacement", metadata, StringComparison.Ordinal);
            Assert.True(conflict.Items[0].ReplacesExisting);
            Assert.True(conflict.Items[2].ReplacesExisting);
            Assert.NotEqual(conflict.Items[0].Source, conflict.Items[2].Source);
            await Assert.ThrowsAsync<McpManagementOperationException>(() => importer.ApplyImportAsync(conflict.Id, [0, 2], default));
            Assert.Equal(0, changes);

            var stale = await importer.PreviewFilesAsync([first], default);
            await catalog.SaveServerAsync(original.Server, original.Headers, original.EnvironmentVariables);
            var changed = await Assert.ThrowsAsync<McpManagementOperationException>(() => importer.ApplyImportAsync(stale.Id, [1, 0], default));
            Assert.Contains("changed after the scan", changed.Message, StringComparison.Ordinal);
            Assert.Single(await catalog.ListServersAsync());
            var delayed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var earlier = importer.PreviewDocumentAsync("slow.json", _ => new(delayed.Task), default);
            var review = await importer.PreviewFilesAsync([first], default);
            delayed.SetResult(await File.ReadAllTextAsync(second));
            await Assert.ThrowsAsync<McpManagementOperationException>(() => earlier);
            Assert.Equal(1, changes);
            await importer.ApplyImportAsync(review.Id, [1], default);
            Assert.Equal(2, changes);
            var servers = await catalog.ListServersAsync();
            Assert.Equal(["chosen"], Assert.Single(servers, s => s.Name == "new").CommandParts);
            var kept = Assert.Single(servers, s => s.Name == "kept");
            Assert.Equal(["original"], kept.CommandParts);
            Assert.Equal("original-secret", (await catalog.GetEnvironmentVariablesAsync(kept))["TOKEN"]);

            // A name appearing in a diagnostic is not a credential reference.
            var invalid = await importer.PreviewDocumentAsync("bad.json", _ => new(
                """{"mcpServers":{"unresolved credential reference":{}}}"""), default);
            Assert.Equal(1, invalid.Skipped);
            Assert.False(invalid.MissingCredentials);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact]
    public async Task ImportSunderConfigurationFileAsync_TracksExternalSourceMetadata()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var importer = new McpEcosystemConfigurationImporter(catalog);
            var configPath = Path.Combine(root, ".config", "sunder", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            await File.WriteAllTextAsync(configPath, """
                {
                  "mcp": {
                    "context7": {
                      "type": "remote",
                      "url": "https://mcp.context7.com/mcp",
                      "oauth": {
                        "enabled": true,
                        "scopes": ["read"]
                      }
                    }
                  }
                }
                """);

            var result = await importer.ImportSunderConfigurationFileAsync(configPath);

            Assert.Equal(1, result.ImportedCount);
            var server = Assert.Single(await catalog.ListServersAsync());
            Assert.True(server.IsExternallyManaged);
            Assert.Equal(McpEcosystemConfigurationImporter.SunderConfigurationSourceKind, server.SourceKind);
            Assert.Equal(Path.GetFullPath(configPath), server.SourceUri);
            Assert.Equal("context7", server.SourceName);
            Assert.False(string.IsNullOrWhiteSpace(server.LastImportedHash));
            Assert.True(server.OAuthEnabled);
            Assert.Equal(["read"], server.OAuthScopes);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ImportSunderConfigurationFileAsync_SkipsManualServerConflict()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var importer = new McpEcosystemConfigurationImporter(catalog);
            var manual = McpConfigurationDocument.Parse(
                "server-1",
                "context7",
                """
                {
                  "type": "remote",
                  "url": "https://old.example.com/mcp"
                }
                """);
            await catalog.SaveServerAsync(manual.Server, manual.Headers, manual.EnvironmentVariables);
            var configPath = Path.Combine(root, ".config", "sunder", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            await File.WriteAllTextAsync(configPath, """
                {
                  "mcp": {
                    "context7": {
                      "type": "remote",
                      "url": "https://new.example.com/mcp"
                    }
                  }
                }
                """);

            var result = await importer.ImportSunderConfigurationFileAsync(configPath);

            Assert.Equal(0, result.ImportedCount);
            Assert.Equal(1, result.SkippedCount);
            Assert.Contains(result.Warnings, warning => warning.Contains("outside this Sunder config source", StringComparison.OrdinalIgnoreCase));
            var server = await catalog.GetServerAsync("server-1");
            Assert.NotNull(server);
            Assert.False(server.IsExternallyManaged);
            Assert.Equal("https://old.example.com/mcp", server.EndpointUrl);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ImportSunderConfigurationFileAsync_UpdatesSameManagedSource()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var importer = new McpEcosystemConfigurationImporter(catalog);
            var configPath = Path.Combine(root, ".config", "sunder", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            await File.WriteAllTextAsync(configPath, """
                {
                  "mcp": {
                    "context7": {
                      "type": "remote",
                      "url": "https://old.example.com/mcp"
                    }
                  }
                }
                """);
            await importer.ImportSunderConfigurationFileAsync(configPath);
            var original = Assert.Single(await catalog.ListServersAsync());

            await File.WriteAllTextAsync(configPath, """
                {
                  "mcp": {
                    "context7": {
                      "type": "remote",
                      "url": "https://new.example.com/mcp"
                    }
                  }
                }
                """);

            var result = await importer.ImportSunderConfigurationFileAsync(configPath);

            Assert.Equal(1, result.ImportedCount);
            var updated = Assert.Single(await catalog.ListServersAsync());
            Assert.Equal(original.ServerId, updated.ServerId);
            Assert.Equal("https://new.example.com/mcp", updated.EndpointUrl);
            Assert.True(updated.IsExternallyManaged);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ImportSunderConfigurationFileAsync_RemovesManagedServersMissingFromSameSource()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var importer = new McpEcosystemConfigurationImporter(catalog);
            var configPath = Path.Combine(root, ".config", "sunder", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            await File.WriteAllTextAsync(configPath, """
                {
                  "mcp": {
                    "one": { "type": "remote", "url": "https://one.example.com/mcp" },
                    "two": { "type": "remote", "url": "https://two.example.com/mcp" }
                  }
                }
                """);
            await importer.ImportSunderConfigurationFileAsync(configPath);

            await File.WriteAllTextAsync(configPath, """
                {
                  "mcp": {
                    "one": { "type": "remote", "url": "https://one.example.com/mcp" }
                  }
                }
                """);

            await importer.ImportSunderConfigurationFileAsync(configPath);

            var server = Assert.Single(await catalog.ListServersAsync());
            Assert.Equal("one", server.Name);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SunderConfigurationSyncService_SyncsGlobalAndWorkspaceConfigurations()
    {
        var root = CreateTempDirectory();
        try
        {
            var home = Path.Combine(root, "home");
            var project = Path.Combine(root, "project");
            Directory.CreateDirectory(project);
            var globalConfigPath = Path.Combine(home, ".config", "sunder", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(globalConfigPath)!);
            await File.WriteAllTextAsync(globalConfigPath, """
                {
                  "mcp": {
                    "global_server": { "type": "remote", "url": "https://global.example.com/mcp" }
                  }
                }
                """);
            var workspaceConfigPath = Path.Combine(project, ".sunder", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(workspaceConfigPath)!);
            await File.WriteAllTextAsync(workspaceConfigPath, """
                {
                  "mcp": {
                    "workspace_server": { "type": "local", "command": ["npx", "-y", "workspace-mcp"] }
                  }
                }
                """);

            var context = new TestPackageContext(Path.Combine(root, "package"));
            var catalog = new McpServerCatalogService(context);
            var importer = new McpEcosystemConfigurationImporter(catalog);
            var workspace = CreateWorkspace(project);
            using var extensionCatalog = new TestExtensionCatalog(new TestRuntimeCatalog([workspace]));
            var syncService = new McpSunderConfigurationSyncService(
                importer,
                extensionCatalog.McpWorkspaces(),
                userProfilePath: home);

            var result = await syncService.SyncAsync();

            Assert.Equal(2, result.ImportedCount);
            var servers = await catalog.ListServersAsync();
            Assert.Contains(servers, server => server.Name == "global_server" && server.EndpointUrl == "https://global.example.com/mcp");
            Assert.Contains(servers, server => server.Name == "workspace_server" && server.CommandParts.SequenceEqual(["npx", "-y", "workspace-mcp"]));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SunderConfigurationSyncService_PropagatesWorkspaceCatalogCallerCancellation()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(Path.Combine(root, "package"));
            var importer = new McpEcosystemConfigurationImporter(new McpServerCatalogService(context));
            var runtimeCatalog = new TestRuntimeCatalog([], blockWorkspaceList: true);
            using var extensionCatalog = new TestExtensionCatalog(runtimeCatalog);
            var syncService = new McpSunderConfigurationSyncService(
                importer,
                extensionCatalog.McpWorkspaces(),
                userProfilePath: root);
            using var cancellation = new CancellationTokenSource();

            var sync = syncService.SyncAsync(cancellation.Token);
            await runtimeCatalog.WorkspaceListStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await cancellation.CancelAsync();

            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            await runtimeCatalog.WorkspaceListCancellationObserved.Task
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task WorkspaceCatalogHandlerFailure_DoesNotCacheAnEmptyInitialization()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(Path.Combine(root, "package"));
            using var importer = new McpEcosystemConfigurationImporter(new McpServerCatalogService(context));
            var runtime = new TestRuntimeCatalog([], failFirstWorkspaceList: true);
            using var extensions = new TestExtensionCatalog(runtime);
            var sync = new McpSunderConfigurationSyncService(importer, extensions.McpWorkspaces(), root, root);
            await using var coordinator = new McpConfigurationCoordinator(importer, sync);

            var failure = await Assert.ThrowsAsync<SunderRpcException>(() => coordinator.InitializeAsync());
            Assert.True(failure.IsHandlerFailure);
            Assert.Equal(1, runtime.WorkspaceListCalls);
            var recovered = await coordinator.InitializeAsync();
            Assert.Same(recovered, await coordinator.InitializeAsync());
            Assert.Equal(2, runtime.WorkspaceListCalls);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SunderConfigurationSyncService_TreatsWorkspaceCatalogRetirementAsUnavailable()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(Path.Combine(root, "package"));
            var importer = new McpEcosystemConfigurationImporter(new McpServerCatalogService(context));
            var runtimeCatalog = new TestRuntimeCatalog([], blockWorkspaceList: true);
            using var extensionCatalog = new TestExtensionCatalog(runtimeCatalog);
            var syncService = new McpSunderConfigurationSyncService(
                importer,
                extensionCatalog.McpWorkspaces(),
                userProfilePath: root);

            var sync = syncService.SyncAsync();
            await runtimeCatalog.WorkspaceListStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var retirement = extensionCatalog.RetireProviderAsync(runtimeCatalog);

            var result = await sync.WaitAsync(TimeSpan.FromSeconds(2));
            await retirement.WaitAsync(TimeSpan.FromSeconds(2));
            await runtimeCatalog.WorkspaceListCancellationObserved.Task
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, result.ImportedCount);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData("duplicate-property")]
    [InlineData("normalized-name-collision")]
    [InlineData("invalid-utf8")]
    [InlineData("oversized")]
    public Task ConfigurationImport_RejectsAdversarialDocumentBeforeMutation(string adversary)
        => AssertConfigurationImportRejectsAdversarialDocumentBeforeMutation(adversary);

    [FileSystemFact(
        TestFileSystemCapability.FileSymbolicLinks,
        "MCP configuration-link rejection requires file symbolic links.")]
    public Task ConfigurationImport_RejectsSymbolicLinkBeforeMutation()
        => AssertConfigurationImportRejectsAdversarialDocumentBeforeMutation("symlink");

    private static async Task AssertConfigurationImportRejectsAdversarialDocumentBeforeMutation(string adversary)
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var existing = McpConfigurationDocument.Parse(
                "existing-id",
                "existing",
                """{ "type": "remote", "url": "https://old.example.com/mcp" }""");
            await catalog.SaveServerAsync(existing.Server, existing.Headers, existing.EnvironmentVariables);
            var configPath = Path.Combine(root, "adversarial.json");
            switch (adversary)
            {
                case "duplicate-property":
                    await File.WriteAllTextAsync(configPath, """{ "mcp": { "new": { "type": "remote", "url": "https://one.example.com", "URL": "https://two.example.com" } } }""");
                    break;
                case "normalized-name-collision":
                    await File.WriteAllTextAsync(configPath, """{ "mcp": { "Foo-Bar": { "type": "remote", "url": "https://one.example.com" }, "foo_bar": { "type": "remote", "url": "https://two.example.com" } } }""");
                    break;
                case "invalid-utf8":
                    await File.WriteAllBytesAsync(configPath, [0xff, 0xfe, 0xfd]);
                    break;
                case "symlink":
                    var targetPath = Path.Combine(root, "target.json");
                    await File.WriteAllTextAsync(targetPath, """{ "mcp": {} }""");
                    File.CreateSymbolicLink(configPath, targetPath);
                    break;
                case "oversized":
                    await File.WriteAllTextAsync(configPath, new string(' ', McpConfigurationSourceReader.MaxDocumentBytes + 1));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(adversary));
            }

            var importer = new McpEcosystemConfigurationImporter(catalog);
            if (adversary == "normalized-name-collision")
            {
                var result = await importer.PreviewFilesAsync([configPath], default);
                Assert.Empty(result.Items);
                Assert.Equal(2, result.Skipped);
            }
            else
            {
                var error = await Assert.ThrowsAsync<McpManagementOperationException>(() => importer.PreviewFilesAsync([configPath], default));
                Assert.DoesNotContain(root, error.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("one.example.com", error.Message, StringComparison.Ordinal);
            }

            var servers = await catalog.ListServersAsync();
            var preserved = Assert.Single(servers);
            Assert.Equal("existing-id", preserved.ServerId);
            Assert.Equal("https://old.example.com/mcp", preserved.EndpointUrl);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CatalogBatch_FailedReplacementRestoresAllPriorMetadataAndSecrets()
    {
        var root = CreateTempDirectory();
        try
        {
            var context = new TestPackageContext(root);
            var catalog = new McpServerCatalogService(context);
            var original = McpConfigurationDocument.Parse(
                "server-1",
                "one",
                """{ "type": "local", "command": ["old"], "env": { "TOKEN": "old-secret" } }""");
            await catalog.SaveServerAsync(original.Server, original.Headers, original.EnvironmentVariables);
            var replacement = McpConfigurationDocument.Parse(
                "SERVER-1",
                "one",
                """{ "type": "local", "command": ["new"], "env": { "TOKEN": "new-secret" } }""",
                original.Server);
            var added = McpConfigurationDocument.Parse(
                "server-2",
                "two",
                """{ "type": "remote", "url": "https://two.example.com/mcp" }""");
            var state = Assert.IsType<TestKeyValueStore>(context.Storage.State);
            state.FailAfterMutationOnSetCall = state.SetCallCount + 2;

            await Assert.ThrowsAsync<IOException>(() => catalog.ApplyBatchAsync(
                [
                    new McpServerCatalogWrite(replacement.Server, replacement.Headers, replacement.EnvironmentVariables),
                    new McpServerCatalogWrite(added.Server, added.Headers, added.EnvironmentVariables),
                ],
                [],
                CancellationToken.None));

            var preserved = Assert.Single(await catalog.ListServersAsync());
            Assert.Equal("server-1", preserved.ServerId);
            Assert.Equal(["old"], preserved.CommandParts);
            Assert.Equal("old-secret", (await catalog.GetEnvironmentVariablesAsync(preserved))["TOKEN"]);
            Assert.Null(await catalog.GetServerAsync("server-2"));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void McpDocumentLimits_AreSecurityRatchets()
    {
        Assert.Equal(2 * 1024 * 1024, McpConfigurationSourceReader.MaxDocumentBytes);
        Assert.Equal(32, McpConfigurationSourceReader.MaxJsonDepth);
    }

    private static string ReadFirstSecretName(string jsonPayload, string propertyName)
    {
        using var document = JsonDocument.Parse(jsonPayload);
        var references = document.RootElement.GetProperty(propertyName);
        return references[0].GetProperty("name").GetString() ?? string.Empty;
    }

    private static StackFragmentImport ToImportFragment(StackFragmentExport fragment)
        => new(
            fragment.FragmentId,
            "younics.ai.agent.mcp",
            "younics.ai.agent.mcp.servers",
            fragment.SchemaId,
            fragment.SchemaVersion,
            fragment.DisplayName,
            fragment.JsonPayload,
            fragment.Description,
            fragment.Files?.Select(file => new StackImportPayloadHandle(
                file.RelativePath,
                file.OpenReadAsync,
                file.Length ?? throw new InvalidOperationException("Test export payload length is required."))).ToArray());

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "sunder-agent-mcp-stack-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static AgentWorkspaceRecord CreateWorkspace(string hostPath)
    {
        var now = DateTimeOffset.UtcNow;
        const string workspaceId = "workspace-1";
        return new AgentWorkspaceRecord(
            workspaceId,
            "Workspace",
            Description: null,
            now,
            now,
            [new AgentWorkspacePathRecord("path-1", workspaceId, hostPath, IsDefault: true, SortOrder: 0, now, now)]);
    }

    private sealed class TestExtensionCatalog : RegressionTestExtensionCatalog
    {
        public TestExtensionCatalog(params IAgentRuntimeCatalog[] runtimeCatalogs)
        {
            foreach (var runtimeCatalog in runtimeCatalogs)
            {
                AddRuntimeCatalog(runtimeCatalog);
            }
        }
    }

    private sealed class TestRuntimeCatalog(
        IReadOnlyList<AgentWorkspaceRecord> workspaces,
        bool blockWorkspaceList = false,
        bool failFirstWorkspaceList = false) : IAgentRuntimeCatalog
    {
        public int WorkspaceListCalls { get; private set; }

        public event Action<Guid>? SessionChanged;

        public event Action<Guid, AgentTurnRecord>? TurnChanged;

        public event Action<string>? ProfileChanged;

        public event Action? ResetRequired;

        public TaskCompletionSource WorkspaceListStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WorkspaceListCancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<AgentSessionRecord> ListSessions() => [];

        public IReadOnlyList<AgentSessionRecord> ListSessionsForProfile(string profileId) => [];

        public IReadOnlyList<AgentSessionRecord> ListSessionsForWorkspace(string workspaceId) => [];

        public AgentSessionRecord? GetSession(Guid sessionId) => null;

        public async ValueTask<IReadOnlyList<AgentWorkspaceRecord>> ListWorkspacesAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++WorkspaceListCalls == 1 && failFirstWorkspaceList)
                throw new SunderRpcException(new(SunderRpcErrorKind.Unavailable, "rpc.provider.handler-fault", "Workspace listing failed."));
            if (!blockWorkspaceList)
            {
                return workspaces;
            }

            WorkspaceListStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return workspaces;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WorkspaceListCancellationObserved.TrySetResult();
                throw;
            }
        }

        public ValueTask<AgentWorkspaceRecord?> GetWorkspaceAsync(
            string workspaceId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<AgentWorkspaceRecord?>(workspaces.FirstOrDefault(workspace =>
                string.Equals(workspace.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase)));
        }

        public AgentProfileRecord? GetSessionProfile(Guid sessionId) => null;


        public AgentSessionContextCheckpointRecord? GetLatestSessionContextCheckpoint(Guid sessionId) => null;

        public AgentRunCheckpointRecord? GetLatestCheckpoint(Guid sessionId) => null;

        public IReadOnlyList<AgentTurnRecord> ListRecentTurns(Guid sessionId, int limit) => [];

        public IReadOnlyList<AgentTurnRecord> ListTurnsBefore(Guid sessionId, DateTimeOffset beforeCreatedAtUtc, Guid beforeTurnId, int limit) => [];

        public IReadOnlyList<AgentTurnRecord> ListTurnsAfter(Guid sessionId, DateTimeOffset afterCreatedAtUtc, Guid afterTurnId, int limit) => [];

        public IReadOnlyList<AgentProfileRecord> ListProfiles() => [];

        public AgentProfileRecord? GetProfile(string profileId) => null;

        public AgentProfileModelBindingRecord? GetSessionModelBinding(Guid sessionId, string capabilityKind) => null;

        public AgentProfileModelBindingRecord? GetModelBinding(string profileId, string capabilityKind) => null;

        public void RaiseUnusedEvents()
        {
            SessionChanged?.Invoke(Guid.Empty);
            TurnChanged?.Invoke(Guid.Empty, null!);
            ProfileChanged?.Invoke(string.Empty);
            ResetRequired?.Invoke();
        }
    }

    private sealed class TestPackageContext(string rootPath) : IPackageContext
    {
        public string PackageId => "younics.ai.agent.mcp";

        public string Version { get; } = "1.2.3";

        public string ContentRootPath => AppContext.BaseDirectory;

        public IPackageStorageContext Storage { get; } = new TestStorageContext(rootPath);

        public IPackageSettings Settings { get; } = new TestSettings();

        public IPackageSecrets Secrets { get; } = new TestSecrets();


        public IPackageLogging Logging { get; } = NullPackageLogging.Instance;
    }

    private sealed class TestStorageContext : IPackageStorageContext
    {
        public TestStorageContext(string rootPath)
        {
            Directory.CreateDirectory(rootPath);
            Files = new TestFileStore(Path.Combine(rootPath, "files"));
            State = new TestKeyValueStore();
            RoleLocalWorkspace = new TestPackageRoleLocalWorkspace(rootPath);
        }

        public IPackageFileStore Files { get; }

        public IPackageKeyValueStore State { get; }
        public IPackageRoleLocalWorkspace RoleLocalWorkspace { get; }
    }

    private sealed class TestFileStore(string rootPath) : TestPackageFileStoreBase(rootPath);

    private sealed class TestKeyValueStore : IPackageKeyValueStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public int SetCallCount { get; private set; }

        public int? FailAfterMutationOnSetCall { get; set; }

        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            return Task.FromResult(_values.GetValueOrDefault(key));
        }

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            TestPackageStorageGuards.Value(value);
            SetCallCount++;
            _values[key] = value;
            if (FailAfterMutationOnSetCall == SetCallCount)
            {
                FailAfterMutationOnSetCall = null;
                throw new IOException("Injected state write failure after mutation.");
            }

            return Task.CompletedTask;
        }

        public Task<bool> ContainsKeyAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            return Task.FromResult(_values.ContainsKey(key));
        }

        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Key(key);
            _values.Remove(key);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListKeysAsync(string? prefix = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Prefix(prefix);
            return Task.FromResult<IReadOnlyList<string>>(_values.Keys
                .Where(key => prefix is null || key.StartsWith(prefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray());
        }
    }

    private sealed class TestSettings : EmptyPackageSettings;

    private sealed class TestSecrets : InMemoryPackageSecrets
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public string? GetSecret(string key)
        {
            TestPackageStorageGuards.Key(key);
            return _values.GetValueOrDefault(key);
        }

        public void SetSecret(string key, string value)
        {
            TestPackageStorageGuards.Key(key);
            TestPackageStorageGuards.Value(value);
            _values[key] = value;
        }

        public void DeleteSecret(string key)
        {
            TestPackageStorageGuards.Key(key);
            _values.Remove(key);
        }
    }
}
