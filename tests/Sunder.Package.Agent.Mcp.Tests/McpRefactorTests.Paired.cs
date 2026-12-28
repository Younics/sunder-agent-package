extern alias McpWorker;
extern alias McpApp;

using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using McpWorker::Sunder.Package.Agent.Mcp;
using McpWorker::Sunder.Package.Agent.Mcp.Runtime;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;
using Xunit;
using ViewModel = McpApp::Sunder.Package.Agent.Mcp.AgentMcpSettingsViewModel;

namespace Sunder.Package.Agent.Tests;

public sealed partial class McpRefactorTests
{
    private const string DraftText = """
        {"type":"remote","enabled":true,"url":"https://example.invalid/mcp","headers":{"X-Test":"test-canary"}}
        """;

    [Theory]
    [InlineData("""{"type":"local","command":["example"],"enabled":false}""")]
    [InlineData("""{"type":"remote","url":"http://localhost/mcp"}""")]
    [InlineData("""{"type":"remote","url":"https://example.invalid/?token=test-canary"}""")]
    [InlineData("""{"type":"remote","url":"https://example.invalid/#test-canary"}""")]
    [InlineData("""{"type":"remote","url":"https://example.invalid","oauth":true}""")]
    [InlineData("""{"type":"remote","url":"https://example.invalid","headers":{"Host":"other.invalid"}}""")]
    [InlineData("""{"type":"remote","url":"https://example.invalid","headers":{"X-Test":"line\nbreak"}}""")]
    [InlineData("""{"type":"remote","url":"https://example.invalid","headers":{"X-Test":""}}""")]
    public async Task PairedDraft_RejectsUnsupportedSettingsBeforeWriting(string text)
    {
        var context = new TestPackageContext();
        var catalog = new McpServerCatalogService(context);
        var failure = await Assert.ThrowsAsync<McpDraftException>(() => catalog.SaveDraftAsync(new("test", text, null), default));
        Assert.DoesNotContain("canary", failure.Message, StringComparison.Ordinal);
        Assert.Empty(await catalog.ListServersAsync());
        Assert.Empty(context.Secrets.Keys);
    }

    [Fact]
    public async Task PairedDraft_StaleEditCannotRedirectOrReuseStoredHeadersOrDeleteHostRecords()
    {
        var context = new TestPackageContext();
        var catalog = new McpServerCatalogService(context);
        var initial = await catalog.SaveDraftAsync(new("New Server", DraftText, null), default);
        var key = McpDraftKey.Of(initial.Server);
        Assert.False(initial.Server.IsEnabled);
        Assert.Equal("new_server", initial.Server.Name);
        Assert.Equal(["X-Test"], initial.SavedHeaders);
        Assert.DoesNotContain("test-canary", JsonSerializer.Serialize(initial), StringComparison.Ordinal);
        Assert.DoesNotContain("test-canary", await context.State.GetValueAsync(
            McpServerCatalogService.BuildServerKey(key.ServerId)), StringComparison.Ordinal);
        var edit = new McpDraftEdit("renamed", initial.Text, key);
        await Assert.ThrowsAsync<McpDraftException>(() => catalog.SaveDraftAsync(
            edit with { Text = initial.Text.Replace("example.invalid", "other.invalid") }, default));
        var updated = await catalog.SaveDraftAsync(edit, default);
        Assert.Equal("test-canary", (await catalog.GetHeadersAsync(updated.Server))["X-Test"]);
        Assert.Equal(2, updated.Server.PersistenceVersion);
        await Assert.ThrowsAsync<McpDraftException>(() => catalog.SaveDraftAsync(edit, default));
        await Assert.ThrowsAsync<McpDraftException>(() => catalog.DeleteDraftAsync(key, default));

        // A local save adopts even a disabled draft. A fresh key cannot restore paired access.
        var stored = (await catalog.GetServerAsync(key.ServerId))!;
        var local = await catalog.SaveEditorServerAsync(McpConfigurationDocument.Parse(
            key.ServerId, stored.Name, updated.Text, stored));
        var localKey = McpDraftKey.Of(local.Server);
        var summary = McpServerCatalogService.PairedSummary(local.Server);
        Assert.False(summary.IsEnabled);
        Assert.Null(summary.SourceKind);
        Assert.Null(summary.EndpointUrl);
        Assert.Empty(summary.HeaderNames);
        await Assert.ThrowsAsync<McpDraftException>(() => catalog.DeleteDraftAsync(localKey, default));
        await Assert.ThrowsAsync<McpDraftException>(() => catalog.SaveDraftAsync(edit with { Existing = localKey }, default));
        Assert.Equal("test-canary", (await catalog.GetHeadersAsync(local.Server))["X-Test"]);
    }

    [Fact]
    public async Task PairedDraft_SavedValuesCanBeReplacedAndRemovedBeforeChangingTheUrl()
    {
        var context = new TestPackageContext();
        var catalog = new McpServerCatalogService(context);
        var initial = await catalog.SaveDraftAsync(new("draft", DraftText, null), default);
        var replaced = await catalog.SaveDraftAsync(new("draft", DraftText.Replace("test-canary", "replacement"),
            McpDraftKey.Of(initial.Server)), default);
        Assert.Equal("replacement", (await catalog.GetHeadersAsync(replaced.Server))["X-Test"]);
        Assert.Single(context.Secrets.Keys);
        const string noHeaders = """{"type":"remote","url":"https://example.invalid/mcp"}""";
        var cleared = await catalog.SaveDraftAsync(new("draft", noHeaders, McpDraftKey.Of(replaced.Server)), default);
        Assert.Empty(cleared.SavedHeaders);
        Assert.Empty(context.Secrets.Keys);
        var moved = await catalog.SaveDraftAsync(new("draft", noHeaders.Replace("example.invalid", "other.invalid"),
            McpDraftKey.Of(cleared.Server)), default);
        Assert.Equal("https://other.invalid/mcp", moved.Server.EndpointUrl);
        Assert.False(moved.Server.IsEnabled);
        Assert.Empty(await catalog.GetHeadersAsync(moved.Server));
    }

    [Fact]
    public async Task PairedDraft_RejectsOversizedBatchesAndNormalizedCollisions()
    {
        var context = new TestPackageContext();
        var catalog = new McpServerCatalogService(context);
        using var importer = new McpEcosystemConfigurationImporter(catalog);
        var collision = await importer.PreviewDraftsAsync(_ => new("""
            {"mcp":{"dupe-name":{"url":"https://one.invalid"},"dupe_name":{"url":"https://two.invalid"}}}
            """), default);
        Assert.Empty(collision.Items);
        Assert.Equal(2, collision.Skipped);
        var oversized = JsonSerializer.Serialize(new
        {
            servers = Enumerable.Range(0, 129).ToDictionary(i => "server" + i, _ => new { url = "https://example.invalid" }),
        });
        await Assert.ThrowsAsync<McpDraftException>(() => importer.PreviewDraftsAsync(_ => new(oversized), default));
        Assert.Empty(await catalog.ListServersAsync());
        Assert.Empty(context.Secrets.Keys);
    }

    [Fact]
    public async Task PairedDraft_ConcurrentSaveAndDeleteAreFencedByTheReviewedRevision()
    {
        var context = new TestPackageContext();
        var catalog = new McpServerCatalogService(context);
        var initial = await catalog.SaveDraftAsync(new("draft", DraftText, null), default);
        var key = McpDraftKey.Of(initial.Server);
        context.State.BlockOnNextSet = true;
        var save = catalog.SaveDraftAsync(new("edited", initial.Text, key), default);
        await context.State.SetStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var delete = catalog.DeleteDraftAsync(key, default);
        context.State.ReleaseSet.SetResult();
        var edited = await save;
        await Assert.ThrowsAsync<McpDraftException>(() => delete);
        await catalog.DeleteDraftAsync(McpDraftKey.Of(edited.Server), default);
        Assert.Empty(await catalog.ListServersAsync());
        Assert.Empty(context.Secrets.Keys);
    }

    [Fact]
    public async Task PairedDraft_ImportIsSeparateFromNativeReviewAndCannotReplaceServers()
    {
        var context = new TestPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(CreateServer("existing", "existing"), Empty, Empty);
        using var importer = new McpEcosystemConfigurationImporter(catalog);
        var native = await importer.PreviewDocumentAsync("native.json",
            _ => new("""{"servers":{"native":{"command":"native-only"}}}"""), default);
        const string input = """
            { // Selected on this device.
              "mcpServers":{
                "command":{"command":"ignored"},
                "existing":{"url":"https://replace.invalid"},
                "unresolved":{"url":"https://unresolved.invalid","headers":{"Token":"${TOKEN}"}},
                "http":{"url":"http://localhost"},
                "auth":{"url":"https://auth.invalid","oauth":true},
                "unselected":{"url":"https://unselected.invalid"},
                "selected":{"url":"https://example.invalid/mcp","enabled":true,"headers":{"X-Test":"test-canary"}},
              }
            }
            """;
        var preview = await importer.PreviewDraftsAsync(_ => new(input), default);
        Assert.Equal(5, preview.Skipped);
        Assert.True(preview.MissingCredentials);
        Assert.Equal(["unselected", "selected"], preview.Items.Select(i => i.Name));
        Assert.All(preview.Items, i => Assert.False(i.ReplacesExisting));
        Assert.DoesNotContain("canary", JsonSerializer.Serialize(preview), StringComparison.Ordinal);
        Assert.Empty(context.Secrets.Keys);
        await Assert.ThrowsAsync<McpDraftException>(() => importer.ApplyDraftsAsync(native.Id, [0], default));
        await Assert.ThrowsAsync<McpManagementOperationException>(() => importer.ApplyImportAsync(preview.Id, [0], default));
        Assert.Equal(1, (await importer.ApplyDraftsAsync(preview.Id, [1], default)).ImportedCount);
        await Assert.ThrowsAsync<McpDraftException>(() => importer.ApplyDraftsAsync(preview.Id, [0], default));
        var servers = await catalog.ListServersAsync();
        Assert.Equal(2, servers.Count);
        Assert.Equal("https://example.com/mcp", (await catalog.GetServerAsync("existing"))!.EndpointUrl);
        var selected = Assert.Single(servers, s => s.Name == "selected");
        Assert.False(selected.IsEnabled);
        Assert.Equal(McpDraftKey.Source, selected.SourceKind);
        Assert.Equal("test-canary", (await catalog.GetHeadersAsync(selected))["X-Test"]);
        Assert.Equal(1, (await importer.ApplyImportAsync(native.Id, [0], default)).ImportedCount);

        var other = await importer.PreviewDraftsAsync(_ => new(input), default);
        Assert.Equal("unselected", Assert.Single(other.Items).Name);
        await catalog.SaveServerAsync(CreateServer("changed", "unselected"), Empty, Empty);
        await Assert.ThrowsAsync<McpManagementOperationException>(() => importer.ApplyDraftsAsync(other.Id, [0], default));
        Assert.Equal("changed", Assert.Single(await catalog.ListServersAsync(), s => s.Name == "unselected").ServerId);
    }

    [Fact]
    public async Task PairedDraft_ProjectOnlySafeMetadataAndErrors()
    {
        var context = new TestPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(CreateServer("server", "host") with
        {
            EndpointUrl = "https://host.invalid/private-canary", SourceUri = "file:///private-canary",
            Description = "private-canary", OAuthClientId = "private-canary", HeaderNames = ["X-Canary"],
        }, new Dictionary<string, string> { ["X-Canary"] = "private-canary" }, Empty);
        await catalog.SaveServerAsync(CreateServer("local", "local") with
        {
            TransportType = ConfiguredMcpTransportType.Stdio, CommandParts = ["private-canary"],
            WorkingDirectory = "private-canary", EndpointUrl = null,
        }, Empty, Empty);
        await context.State.SetValueAsync(McpServerCatalogService.BuildServerKey("invalid"), "private-canary");
        await using var connections = new McpClientConnectionManager(NullLoggerFactory.Instance, new FakeConnectionFactory());
        await using var configuration = new McpConfigurationCoordinator(new McpEcosystemConfigurationImporter(catalog), null);
        var service = new McpManagementService(catalog, new(catalog), configuration, new(catalog, connections, null), new(null, connections));
        context.Secrets.BlockReads = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var projected = await McpManagementContent.ReadResponseAsync<McpProjection>(service.PairedCatalogAsync(timeout.Token), timeout.Token);
        Assert.Equal(2, projected.Servers!.Count);
        Assert.Null(projected.Diagnostics);
        Assert.NotEmpty(catalog.LastDiagnostics);
        Assert.DoesNotContain("canary", JsonSerializer.Serialize(projected), StringComparison.OrdinalIgnoreCase);
        Assert.False(context.Secrets.ReadStarted.Task.IsCompleted);
        await using var body = McpManagementContent.Create(new McpDraftEdit("name",
            """{"type":"remote","url":"https://example.invalid","headers":{"private-canary":1}}""", null), "edit.json");
        var failure = await Assert.ThrowsAsync<SunderRpcException>(() => service.SaveDraftAsync(body).AsTask());
        Assert.Equal("mcp.management.failed", failure.Error.Code);
        Assert.DoesNotContain("canary", failure.Message, StringComparison.Ordinal);
        await using var large = SunderContent.FromBytes(new byte[McpManagementContent.MaxImportBytes + 1], "application/json", "big.json");
        await Assert.ThrowsAsync<SunderRpcException>(() => service.PreviewDraftsAsync(large).AsTask());
        await using var invalid = SunderContent.FromBytes(new byte[] { 0xff }, "application/json", "bad.json");
        await Assert.ThrowsAsync<SunderRpcException>(() => service.PreviewDraftsAsync(invalid).AsTask());
    }

    [Fact]
    public async Task PairedDraft_ReaderConsumesAtMostOneByteBeyondItsLimit()
    {
        const int limit = McpManagementContent.MaxImportBytes;
        using var large = new MemoryStream(new byte[limit * 2]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ViewModel.ReadPickedDocumentAsync(large, default));
        Assert.Equal(limit + 1, large.Position);
        using var exact = new MemoryStream(new byte[limit]);
        Assert.Equal(limit, (await ViewModel.ReadPickedDocumentAsync(exact, default)).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => ViewModel.ReadPickedDocumentAsync(exact, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ViewModel.ReadPickedDocumentAsync(large, new(true)));
        Assert.Equal(limit + 1, large.Position);
    }

    [Fact]
    public Task PairedDraft_SaveReconcilesOtherServersWhenItSupersedesACatalogRead()
        => SettingsDispatcher.RunAsync(async dispatcher =>
        {
            var context = new TestPackageContext();
            var catalog = new McpServerCatalogService(context);
            await using var connections = new McpClientConnectionManager(NullLoggerFactory.Instance, new FakeConnectionFactory());
            using var fixture = CreateSettingsViewModel(context, catalog, connections, dispatcher, paired: true);
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            model.CreateServerCommand.Execute(null);
            model.Name = "draft";
            model.EditorText = DraftText;
            var snapshot = model.CaptureEditorSnapshot();
            var parsed = McpApp::Sunder.Package.Agent.Mcp.McpConfigurationDocument.Parse("new", snapshot.Name, snapshot.EditorText);
            var saved = await fixture.Gateway.SaveAsync(parsed);
            await WaitUntilAsync(() => model.Servers.Count == 1);

            // Another writer shares storage. Its only notification is the read
            // already queued on the dispatcher when our save response arrives.
            await new McpServerCatalogService(context).SaveServerAsync(CreateServer("host", "host"), Empty, Empty);
            var read = model.ReloadServersAsync(default);
            Assert.False(read.IsCompleted);
            model.AcceptSaved(snapshot, new(snapshot.EditorText, parsed), saved);
            await read;
            await WaitUntilAsync(() => model.Servers.Count == 2);
            Assert.Equal(["draft", "host"], model.Servers.Select(row => row.DisplayName));
            Assert.Equal(saved.Server.ServerId, model.SelectedServer?.ServerId);
            Assert.DoesNotContain("test-canary", model.EditorText, StringComparison.Ordinal);
        });

    [Fact]
    public Task PairedDraft_ViewPreservesConflictingEditsUntilLocalAdoption()
        => SettingsDispatcher.RunAsync(async dispatcher =>
        {
            var context = new TestPackageContext();
            var catalog = new McpServerCatalogService(context);
            var initial = await catalog.SaveDraftAsync(new("draft", DraftText, null), default);
            await using var connections = new McpClientConnectionManager(NullLoggerFactory.Instance, new FakeConnectionFactory());
            using var fixture = CreateSettingsViewModel(context, catalog, connections, dispatcher, paired: true);
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            model.ActivateServer(Assert.Single(model.Servers));
            await model.CurrentDocumentLoad;
            model.EditorText = DraftText;
            var changed = await catalog.SaveDraftAsync(new("changed", initial.Text, McpDraftKey.Of(initial.Server)), default);
            await model.RefreshCatalogAsync();
            Assert.Equal(DraftText, model.EditorText);
            Assert.True(model.IsStatusWarning);
            Assert.False(model.DeleteCommand.CanExecute(null));
            await model.SaveCommand.ExecuteAsync(null);
            Assert.True(model.IsStatusError);
            var actual = (await catalog.GetServerAsync(changed.Server.ServerId))!;
            Assert.Equal("changed", actual.Name);
            await catalog.SaveEditorServerAsync(McpConfigurationDocument.Parse(actual.ServerId, "owned", changed.Text, actual));
            await model.RefreshCatalogAsync();
            Assert.True(model.IsHostManaged);
            Assert.Empty(model.EditorText);
            Assert.False(model.HasUnsavedChanges);
            Assert.False(model.DeleteCommand.CanExecute(null));
            Assert.False(model.SaveCommand.CanExecute(null));
        });

    [Fact]
    public Task PairedDraft_ViewKeepsHostEntriesReadOnlyAndDropsLatePickerResults()
        => SettingsDispatcher.RunAsync(async dispatcher =>
        {
            var context = new TestPackageContext();
            var catalog = new McpServerCatalogService(context);
            await catalog.SaveServerAsync(CreateServer("native", "host"), Empty, Empty);
            var factory = new FakeConnectionFactory();
            await using var connections = new McpClientConnectionManager(NullLoggerFactory.Instance, factory);
            using var fixture = CreateSettingsViewModel(context, catalog, connections, dispatcher, paired: true);
            var model = fixture.ViewModel;
            await model.InitializeAsync();
            model.ActivateServer(Assert.Single(model.Servers));
            await model.CurrentDocumentLoad;
            Assert.True(model.IsHostManaged);
            Assert.False(model.ShowManagement);
            Assert.True(model.IsEditorReadOnly);
            Assert.Empty(model.EditorText);
            Assert.False(model.SaveCommand.CanExecute(null));
            Assert.False(model.DeleteCommand.CanExecute(null));
            Assert.False(model.DiscoverToolsCommand.CanExecute(null));
            Assert.False(model.ImportCommonConfigurationsCommand.CanExecute(null));
            model.BackToServerListCommand.Execute(null);
            await model.ImportPickedFileAsync(() => Task.FromResult<IReadOnlyList<IStorageFile>>([]), default);
            Assert.Null(model.Review);
            await Assert.ThrowsAsync<InvalidOperationException>(() => model.ImportPickedFileAsync(
                () => throw new InvalidOperationException("fatal", new OutOfMemoryException()), default));
            var late = new TaskCompletionSource<IReadOnlyList<IStorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dismissed = model.ImportPickedFileAsync(() => late.Task, default);
            var newer = model.ImportPickedFileAsync(() => throw new IOException("fixture-private"), default);
            await newer;
            Assert.True(model.IsStatusError);
            Assert.DoesNotContain("fixture-private", model.StatusText, StringComparison.Ordinal);
            var stale = DispatchProxy.Create<IStorageFile, DraftFile>();
            late.SetResult([stale]);
            await dismissed.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, ((DraftFile)stale).Disposals);
            var picked = DispatchProxy.Create<IStorageFile, DraftFile>();
            var file = (DraftFile)picked;
            var import = model.ImportPickedFileAsync(() => Task.FromResult<IReadOnlyList<IStorageFile>>([picked]), default);
            model.CreateServerCommand.Execute(null);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(DraftText));
            file.Read.SetResult(stream);
            await import;
            Assert.False(stream.CanRead);
            Assert.Equal(1, file.Disposals);
            Assert.Null(model.Review);
            Assert.DoesNotContain("command", model.EditorText, StringComparison.Ordinal);
            model.Name = "draft";
            model.EditorText = DraftText;
            await model.SaveCommand.ExecuteAsync(null);
            Assert.False(model.HasStatus, model.StatusText);
            Assert.False(model.SelectedServer!.IsEnabled);
            Assert.DoesNotContain("test-canary", model.EditorText, StringComparison.Ordinal);
            Assert.True(model.ShowManagement);
            Assert.True(model.DeleteCommand.CanExecute(null));
            await model.DeleteCommand.ExecuteAsync(null);
            Assert.Equal("host", Assert.Single(await catalog.ListServersAsync()).Name);
            Assert.Equal(0, factory.ConnectCount);
        });

    public class DraftFile : DispatchProxy
    {
        public TaskCompletionSource<Stream> Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IStorageFile.OpenReadAsync): return Read.Task;
                case nameof(IDisposable.Dispose): Disposals++; return null;
                default: throw new NotSupportedException();
            }
        }
    }
}
