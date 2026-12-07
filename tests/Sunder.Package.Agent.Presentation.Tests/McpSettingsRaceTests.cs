extern alias McpApp;
extern alias McpWorker;

using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using McpWorker::Sunder.Package.Agent.Mcp;
using McpWorker::Sunder.Package.Agent.Mcp.Runtime;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using Sunder.Package.Agent.Tests;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Logging;
using Xunit;
using AgentMcpSettingsViewModel = McpApp::Sunder.Package.Agent.Mcp.AgentMcpSettingsViewModel;
using McpStatusKind = McpApp::Sunder.Package.Agent.Mcp.McpStatusKind;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed class McpSettingsRaceTests
{
    [AvaloniaFact]
    public async Task InitializationFailure_IsObservedAndPresented()
    {
        var context = new ControlledMcpPackageContext();
        context.State.ListKeysFailure = new InvalidOperationException("Injected MCP catalog failure.");
        var catalog = new McpServerCatalogService(context);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        using var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));

        var first = viewModel.InitializeAsync();
        var second = viewModel.InitializeAsync();
        await Task.WhenAll(first, second);

        AdaptiveEditorLifecycleContract.SharedInitialization(Adapt(viewModel), first, second);
        Assert.Same(first, second);
        Assert.Equal(McpStatusKind.Error, viewModel.StatusKind);
        Assert.Contains("Injected MCP catalog failure", viewModel.StatusText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task QuickSelection_DisablesSaveUntilSelectedDocumentCompletes()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(Server("alpha"), Empty, Empty, TestContext.Current.CancellationToken);
        await catalog.SaveServerAsync(Server("beta"), Empty, Empty, TestContext.Current.CancellationToken);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        using var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        await GetTask(viewModel, "Initialization");
        var read = context.State.BlockRead(ServerStorageKey("beta"));

        viewModel.SelectedServer = viewModel.Servers.Single(server => server.ServerId == "beta");
        var load = GetTask(viewModel, "CurrentDocumentLoad");

        AdaptiveEditorLifecycleContract.HydrationBlocksMutation(Adapt(viewModel));
        Assert.True(viewModel.IsDocumentLoading);
        Assert.False(viewModel.IsDocumentReady);
        Assert.False(viewModel.SaveCommand.CanExecute(null));
        var writesBeforeBlockedSave = context.State.WriteCount;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Equal(writesBeforeBlockedSave, context.State.WriteCount);
        await read.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        read.Release.SetResult();
        await load;

        Assert.False(viewModel.IsDocumentLoading);
        Assert.True(viewModel.IsDocumentReady);
        Assert.True(viewModel.SaveCommand.CanExecute(null));
        Assert.Equal("beta", viewModel.Name);
    }

    [AvaloniaFact]
    public async Task RapidSelection_StaleDocumentCannotOverwriteCurrentSelection()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(Server("alpha"), Empty, Empty, TestContext.Current.CancellationToken);
        await catalog.SaveServerAsync(Server("beta"), Empty, Empty, TestContext.Current.CancellationToken);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        McpFixturePhaseLog.Mark("RapidSelection:before-CreateRuntime");
        await using var runtime = CreateRuntime(context, catalog, manager);
        McpFixturePhaseLog.Mark("RapidSelection:after-CreateRuntime");
        McpFixturePhaseLog.Mark("RapidSelection:before-view-model-construction");
        using var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        McpFixturePhaseLog.Mark("RapidSelection:after-view-model-construction");
        await AwaitPhaseAsync(GetTask(viewModel, "Initialization"), "initialization");
        McpFixturePhaseLog.Mark("RapidSelection:after-initialization");
        var read = context.State.BlockRead(ServerStorageKey("beta"));

        viewModel.SelectedServer = viewModel.Servers.Single(server => server.ServerId == "beta");
        var staleLoad = GetTask(viewModel, "CurrentDocumentLoad");
        await read.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        viewModel.SelectedServer = viewModel.Servers.Single(server => server.ServerId == "alpha");
        await AwaitPhaseAsync(GetTask(viewModel, "CurrentDocumentLoad"), "replacement document load");
        McpFixturePhaseLog.Mark("RapidSelection:after-replacement-document-load");
        read.Release.SetResult();
        await AwaitPhaseAsync(staleLoad, "retired document load");
        McpFixturePhaseLog.Mark("RapidSelection:after-retired-document-load");

        AdaptiveEditorLifecycleContract.CurrentSelectionWins(
            Adapt(viewModel),
            "alpha",
            "beta");
        Assert.Equal("alpha", viewModel.SelectedServer?.ServerId);
        Assert.Equal("alpha", viewModel.Name);
        McpFixturePhaseLog.Mark("RapidSelection:assertions-complete");
    }

    [AvaloniaFact]
    public async Task RapidSelection_StaleConnectionStatusCannotOverwriteCurrentServer()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(
            Server("alpha") with { IsEnabled = false },
            Empty,
            Empty,
            TestContext.Current.CancellationToken);
        await catalog.SaveServerAsync(
            Server("beta") with { IsEnabled = false, OAuthEnabled = true },
            Empty,
            Empty,
            TestContext.Current.CancellationToken);
        await catalog.SaveServerAsync(
            Server("gamma"),
            Empty,
            Empty,
            TestContext.Current.CancellationToken);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var oauth = new McpOAuthService(context);
        await using var runtime = CreateRuntime(context, catalog, manager, oauth);
        using var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        await GetTask(viewModel, "Initialization");
        var blockedSecret = context.SecretsStore.BlockNextRead();

        viewModel.SelectedServer = viewModel.Servers.Single(server => server.ServerId == "beta");
        var staleStatus = GetTask(viewModel, "CurrentConnectionStatusLoad");
        await blockedSecret.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        viewModel.SelectedServer = viewModel.Servers.Single(server => server.ServerId == "gamma");
        await GetTask(viewModel, "CurrentConnectionStatusLoad");

        blockedSecret.Release.TrySetResult();
        await staleStatus;

        Assert.Equal("gamma", viewModel.SelectedServer?.ServerId);
        Assert.Equal(McpApp::Sunder.Package.Agent.Mcp.Services.McpConnectionStatusKind.Idle, viewModel.ConnectionStatusKind);
        Assert.Equal("Disconnected", viewModel.ConnectionStatusText);
    }

    [AvaloniaFact]
    public async Task MaskedEditor_CopiesRedactedTextAndClearsSubmittedTextAndUndoWhileAnotherEditIsIncomplete()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(Server("alpha") with { HeaderNames = ["X-Test"] },
            new Dictionary<string, string> { ["X-Test"] = "initial-canary" }, Empty);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        var model = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        using var view = new McpApp::Sunder.Package.Agent.Mcp.AgentMcpSettingsView(model);
        var window = new Window { Content = view, Width = 1000, Height = 780 };
        window.Show();
        try
        {
            await model.InitializeAsync();
            model.ActivateServer(Assert.Single(model.Servers));
            await model.CurrentDocumentLoad;
            model.IsConfigurationExpanded = true;
            window.UpdateLayout();
            var editor = view.FindControl<TextEditor>("ConfigEditor")!;
            var textView = editor.TextArea.TextView;
            textView.EnsureVisualLines();
            Assert.Single(textView.VisualLines.SelectMany(line => line.Elements).OfType<FormattedTextElement>(),
                element => element.DocumentLength == 0);
            editor.Select(0, editor.Text.Length);
            editor.Copy();
            var copied = await window.Clipboard!.TryGetTextAsync();
            Assert.Equal(editor.SelectedText, copied);
            Assert.Contains("\"X-Test\": \"\"", copied);
            Assert.DoesNotContain("initial-canary", copied);
            editor.Select(editor.Text.IndexOf("\"\"", StringComparison.Ordinal) + 1, 0);
            editor.TextArea.PerformTextInput("***");
            Assert.Contains("\"X-Test\": \"***\"", model.EditorText);

            var write = context.State.BlockNextWrite();
            var save = model.SaveCommand.ExecuteAsync(null);
            await write.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            editor.Select(1, 0);
            editor.TextArea.PerformTextInput("incomplete");
            write.Release.SetResult();
            await save.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("incomplete", editor.Text);
            Assert.DoesNotContain("***", editor.Text);
            Assert.Contains("\"X-Test\": \"\"", editor.Text);
            Assert.False(editor.Document.UndoStack.CanUndo);
            var record = (await catalog.GetServerAsync("alpha"))!;
            Assert.Equal("***", (await catalog.GetHeadersAsync(record))["X-Test"]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LateCatalogDocumentAndPresentationCannotRestoreAReplacedServerRevision()
    {
        var original = new McpApp::Sunder.Package.Agent.Mcp.ConfiguredMcpServerRecord
        {
            ServerId = "alpha", Name = "old", PersistenceVersion = 1,
            TransportType = McpApp::Sunder.Package.Agent.Mcp.ConfiguredMcpTransportType.HttpSse, EndpointUrl = "https://old.example/mcp",
        };
        var replacement = original with { Name = "new", PersistenceVersion = 2, EndpointUrl = "https://new.example/mcp" };
        var gateway = new SettingsLayoutFixtures.McpGateway
        {
            Servers = [original],
            DiscoveryResult = new(new("alpha", McpApp::Sunder.Package.Agent.Mcp.Services.McpConnectionStatusKind.Error, "Old failure", 0), "", "Old failure"),
        };
        await gateway.DiscoverAsync(original, false, CancellationToken.None);
        using var model = new AgentMcpSettingsViewModel(gateway, new(new SettingsTaskQueueFixture()));
        await model.InitializeAsync();

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.HoldReads = release.Task;
        var oldCatalog = model.ReloadServersAsync(CancellationToken.None);
        model.ActivateServer(Assert.Single(model.Servers));
        var oldDocument = model.CurrentDocumentLoad;
        var oldPresentation = model.CurrentConnectionStatusLoad;
        try
        {
            Assert.All(new[] { oldCatalog, oldDocument, oldPresentation }, task => Assert.False(task.IsCompleted));
            gateway.HoldReads = null;
            gateway.Servers = [replacement];
            gateway.DiscoveryResult = new(new("alpha", McpApp::Sunder.Package.Agent.Mcp.Services.McpConnectionStatusKind.Connected,
                "Connected", 1, ToolCount: 1, ToolNames: ["replacement_tool"]), "", "New connection");
            await model.RefreshCatalogAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(oldCatalog, oldDocument, oldPresentation);

        Assert.Equal(2, Assert.Single(model.Servers).PersistenceVersion);
        Assert.Equal("Connected", model.SelectedServer?.Status);
        Assert.Equal("New connection", model.ConnectionDiagnosticsText);
        Assert.Equal(["replacement_tool"], model.ToolNames);
        Assert.Equal("new", model.Name);
        Assert.Contains(replacement.EndpointUrl!, model.EditorText, StringComparison.Ordinal);
        Assert.Equal(2, model.LoadedDocument?.Server.PersistenceVersion);
    }

    [AvaloniaFact]
    public async Task DirtyEditorCannotOverwriteAReplacementRevisionOfTheSameServer()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        var original = Server("alpha") with { HeaderNames = ["X-Test"] };
        await catalog.SaveServerAsync(original, new Dictionary<string, string> { ["X-Test"] = "first" }, Empty);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        using var jobs = new McpApp::Sunder.Package.Agent.Mcp.McpSettingsJobs(new SettingsTaskQueueFixture());
        using var model = new AgentMcpSettingsViewModel(runtime.Gateway, jobs);
        await model.InitializeAsync();
        model.ActivateServer(Assert.Single(model.Servers));
        await model.CurrentDocumentLoad;
        model.Name = "pending_edit";
        var editedRevision = model.LoadedDocument!.Server.PersistenceVersion;

        await catalog.SaveServerAsync(original with { HeaderNames = ["X-New"] },
            new Dictionary<string, string> { ["X-New"] = "replacement" }, Empty);
        await model.RefreshCatalogAsync();
        Assert.True(model.SelectedServer!.PersistenceVersion > editedRevision);
        Assert.Equal(editedRevision, model.LoadedDocument.Server.PersistenceVersion);
        Assert.Equal(["X-Test"], model.LoadedDocument.SavedHeaders);
        await model.SaveCommand.ExecuteAsync(null);
        Assert.Contains("changed", model.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("pending_edit", model.Name);
        var stored = (await catalog.GetServerAsync("alpha"))!;
        Assert.Equal("alpha", stored.Name);
        Assert.Equal("replacement", (await catalog.GetHeadersAsync(stored))["X-New"]);
    }

    [AvaloniaFact]
    public async Task EditDuringSave_IsNotOverwrittenByCatalogReload()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(Server("alpha"), Empty, Empty, TestContext.Current.CancellationToken);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        using var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        await GetTask(viewModel, "Initialization");
        viewModel.ActivateServer(Assert.Single(viewModel.Servers));
        await viewModel.CurrentDocumentLoad;
        var write = context.State.BlockNextWrite();
        var newerEdit = """
            {
              "type": "remote",
              "url": "https://newer.example/mcp"
            }
            """;

        var save = viewModel.SaveCommand.ExecuteAsync(null);
        await write.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        viewModel.EditorText = newerEdit;
        write.Release.SetResult();
        await save;

        AdaptiveEditorLifecycleContract.EditDuringSaveRemainsDirty(
            Adapt(
                viewModel,
                isDirty: () => viewModel.StatusText.Contains(
                    "remain unsaved",
                    StringComparison.OrdinalIgnoreCase)),
            newerEdit);
        Assert.Equal(newerEdit, viewModel.EditorText);
        Assert.Contains("remain unsaved", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task EditedSelection_SurvivesCompactResizeAndLateSaveCompletion()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(Server("alpha"), Empty, Empty, TestContext.Current.CancellationToken);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        using var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        await GetTask(viewModel, "Initialization");
        Assert.Null(viewModel.SelectedServer);
        var selected = Assert.Single(viewModel.Servers);
        viewModel.ActivateServer(selected);
        await viewModel.CurrentDocumentLoad;
        viewModel.EditorText = """
            {
              "type": "remote",
              "url": "https://edited.example/mcp"
            }
            """;

        viewModel.IsCompactLayout = true;

        Assert.Same(selected, viewModel.SelectedServer);
        Assert.True(viewModel.IsEditorActive);
        var write = context.State.BlockNextWrite();
        var save = viewModel.SaveCommand.ExecuteAsync(null);
        await write.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        viewModel.IsCompactLayout = false;
        write.Release.TrySetResult();
        await save.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("alpha", viewModel.SelectedServer?.ServerId);
        Assert.True(viewModel.ShowEditorPane);
    }

    [AvaloniaFact]
    public async Task BackRetiresNonCooperativeDocumentLoadAndCreateDoesNotWaitForIt()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(Server("alpha"), Empty, Empty, TestContext.Current.CancellationToken);
        await catalog.SaveServerAsync(Server("beta"), Empty, Empty, TestContext.Current.CancellationToken);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        using var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        await GetTask(viewModel, "Initialization");
        var read = context.State.BlockRead(ServerStorageKey("beta"));
        viewModel.SelectedServer = viewModel.Servers.Single(server => server.ServerId == "beta");
        var load = GetTask(viewModel, "CurrentDocumentLoad");
        await read.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        await AdaptiveEditorLifecycleContract.RetiredWorkCannotPublishAsync(
            Adapt(viewModel),
            async () =>
            {
                viewModel.BackToServerListCommand.Execute(null);
                viewModel.CreateServerCommand.Execute(null);
                // Retirement must finish while the non-cooperative read is still blocked.
                await load.WaitAsync(TimeSpan.FromSeconds(2));
                // Back/Create publish the new draft through queued operation notifications.
                // Drain those before measuring publications caused by the old read's release.
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                Assert.False(read.Release.Task.IsCompleted);
                Assert.True(viewModel.IsDocumentReady);
                Assert.Empty(viewModel.Name);
            },
            () => read.Release.TrySetResult(),
            read.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.True(viewModel.IsDocumentReady);
        Assert.False(viewModel.IsDocumentLoading);
        Assert.True(viewModel.IsEditorActive || !viewModel.IsCompactLayout);
        Assert.Empty(viewModel.Name);
    }

    [AvaloniaFact]
    public async Task Disposal_CancelsDocumentLoadAndSuppressesLateStateCallbacks()
    {
        var context = new ControlledMcpPackageContext();
        var catalog = new McpServerCatalogService(context);
        await catalog.SaveServerAsync(Server("alpha"), Empty, Empty, TestContext.Current.CancellationToken);
        await catalog.SaveServerAsync(Server("beta"), Empty, Empty, TestContext.Current.CancellationToken);
        await using var manager = new McpClientConnectionManager(NullLoggerFactory.Instance);
        await using var runtime = CreateRuntime(context, catalog, manager);
        var viewModel = new AgentMcpSettingsViewModel(runtime.Gateway, new(new SettingsTaskQueueFixture()));
        await GetTask(viewModel, "Initialization");
        var read = context.State.BlockRead(ServerStorageKey("beta"));
        viewModel.SelectedServer = viewModel.Servers.Single(server => server.ServerId == "beta");
        var load = GetTask(viewModel, "CurrentDocumentLoad");
        await read.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        var notifications = 0;
        viewModel.PropertyChanged += (_, _) => Interlocked.Increment(ref notifications);

        await AdaptiveEditorLifecycleContract.RetiredWorkCannotPublishAsync(
            Adapt(viewModel, publicationCount: () => Volatile.Read(ref notifications)),
            viewModel.Dispose,
            read.Release.SetResult,
            load);

    }

    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>();

    private static string ServerStorageKey(string serverId)
        => Sunder.Sdk.Storage.PackageStorageKeyFactory.Create(
            "mcp.catalog.server",
            1,
            serverId.ToUpperInvariant());

    private static ConfiguredMcpServerRecord Server(string id) => new()
    {
        ServerId = id,
        Name = id,
        DisplayName = id,
        IsEnabled = true,
        TransportType = ConfiguredMcpTransportType.HttpSse,
        EndpointUrl = $"https://{id}.example/mcp",
        CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
    };

    private static McpManagementGatewayFixture CreateRuntime(
        IPackageContext context,
        McpServerCatalogService catalog,
        McpClientConnectionManager manager,
        McpOAuthService? oauth = null)
        => McpManagementGatewayFixture.Create(context, catalog, manager, oauth);

    private static IAdaptiveEditorLifecycleAdapter Adapt(
        AgentMcpSettingsViewModel viewModel,
        Func<bool>? isDirty = null,
        Func<int>? publicationCount = null)
        => new DelegateAdaptiveEditorLifecycleAdapter(
            "MCP",
            () => new AdaptiveEditorSnapshot(
                IsHydrating: !viewModel.IsDisposed && viewModel.IsDocumentLoading,
                CanMutate: !viewModel.IsDisposed && viewModel.SaveCommand.CanExecute(null),
                IsBusy: !viewModel.IsDisposed && viewModel.IsBusy,
                IsDirty: isDirty?.Invoke() ?? false,
                viewModel.SelectedServer?.ServerId,
                viewModel.EditorText,
                publicationCount?.Invoke() ?? 0,
                viewModel.IsRuntimeAvailable
                    ? AdaptiveEditorRuntimeState.Available
                    : AdaptiveEditorRuntimeState.Unavailable),
            viewModel);

    private static Task GetTask(object instance, string propertyName)
        => Assert.IsAssignableFrom<Task>(instance.GetType()
            .GetProperty(propertyName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(instance));

    private static async Task AwaitPhaseAsync(Task task, string phase)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"MCP race fixture timed out during {phase}.", exception);
        }
    }

    private sealed class ControlledMcpPackageContext : IPackageContext
    {
        private readonly ControlledStorage _storage;

        public ControlledMcpPackageContext()
        {
            State = new ControlledKeyValueStore();
            SecretsStore = new ControlledSecrets();
            _storage = new ControlledStorage(State);
        }

        public ControlledKeyValueStore State { get; }
        public ControlledSecrets SecretsStore { get; }
        public string PackageId => "test.mcp.presentation";
        public string Version { get; } = "1.0.0";
        public string ContentRootPath => AppContext.BaseDirectory;
        public IPackageStorageContext Storage => _storage;
        public IPackageSettings Settings { get; } = new EmptySettings();
        public IPackageSecrets Secrets => SecretsStore;
        public IPackageLogging Logging => NullPackageLogging.Instance;
    }

    private sealed class ControlledStorage(IPackageKeyValueStore state) : IPackageStorageContext
    {
        public IPackageFileStore Files { get; } = new EmptyFiles();
        public IPackageKeyValueStore State => state;
        public IPackageRoleLocalWorkspace RoleLocalWorkspace { get; } = new EmptyWorkspace();
    }

    private sealed class ControlledKeyValueStore : IPackageKeyValueStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);
        private ReadBlock? _readBlock;
        private WriteBlock? _writeBlock;

        public int WriteCount { get; private set; }

        public Exception? ListKeysFailure { get; set; }

        public ReadBlock BlockRead(string key)
        {
            TestPackageStorageGuards.Key(key);
            Assert.True(_values.ContainsKey(key), $"Cannot block missing storage key '{key}'.");
            var block = new ReadBlock(key);
            _readBlock = block;
            return block;
        }

        public WriteBlock BlockNextWrite()
        {
            var block = new WriteBlock();
            _writeBlock = block;
            return block;
        }

        public async Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
        {
            TestPackageStorageGuards.Key(key);
            var block = _readBlock;
            if (block is not null && string.Equals(block.Key, key, StringComparison.Ordinal))
            {
                block.Started.TrySetResult();
                await block.Release.Task.ConfigureAwait(false);
                Interlocked.CompareExchange(ref _readBlock, null, block);
                block.Completed.TrySetResult();
            }

            return _values.GetValueOrDefault(key);
        }

        public async Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            TestPackageStorageGuards.Key(key);
            TestPackageStorageGuards.Value(value);
            var block = Interlocked.Exchange(ref _writeBlock, null);
            if (block is not null)
            {
                block.Started.TrySetResult();
                await block.Release.Task.ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            _values[key] = value;
            WriteCount++;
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
            _values.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListKeysAsync(
            string? prefix = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TestPackageStorageGuards.Prefix(prefix);
            return ListKeysFailure is { } failure
                ? Task.FromException<IReadOnlyList<string>>(failure)
                : Task.FromResult<IReadOnlyList<string>>(_values.Keys
                    .Where(key => prefix is null || key.StartsWith(prefix, StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal)
                    .ToArray());
        }
    }

    private sealed class ReadBlock(string key)
    {
        public string Key { get; } = key;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class WriteBlock
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class EmptyFiles : IPackageFileStore
    {
        public Task<byte[]?> ReadAsync(string relativePath, CancellationToken cancellationToken = default) { TestPackageStorageGuards.RelativePath(relativePath); return Task.FromResult<byte[]?>(null); }
        public Task WriteAsync(string relativePath, ReadOnlyMemory<byte> contents, CancellationToken cancellationToken = default) { TestPackageStorageGuards.RelativePath(relativePath); TestPackageStorageGuards.FileLength(contents.Length); return Task.CompletedTask; }
        public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default) { TestPackageStorageGuards.RelativePath(relativePath); return Task.CompletedTask; }
    }

    private sealed class EmptySettings : IPackageSettings
    {
        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetStoredValueAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class EmptySecrets : IPackageSecrets
    {
        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default) { TestPackageStorageGuards.Key(key); return Task.FromResult<string?>(null); }
        public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken = default) { TestPackageStorageGuards.Key(key); TestPackageStorageGuards.Value(value); return Task.CompletedTask; }
        public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default) { TestPackageStorageGuards.Key(key); return Task.CompletedTask; }
    }

    public sealed class ControlledSecrets : IPackageSecrets
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);
        private SecretReadBlock? _nextRead;

        public SecretReadBlock BlockNextRead()
        {
            var block = new SecretReadBlock();
            Assert.Null(Interlocked.Exchange(ref _nextRead, block));
            return block;
        }

        public async Task<string?> GetSecretAsync(
            string key,
            CancellationToken cancellationToken = default)
        {
            TestPackageStorageGuards.Key(key);
            var block = Interlocked.Exchange(ref _nextRead, null);
            if (block is not null)
            {
                block.Started.TrySetResult();
                await block.Release.Task;
            }
            return _values.GetValueOrDefault(key);
        }

        public Task SetSecretAsync(
            string key,
            string value,
            CancellationToken cancellationToken = default)
        {
            TestPackageStorageGuards.Key(key);
            TestPackageStorageGuards.Value(value);
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            TestPackageStorageGuards.Key(key);
            _values.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }

    public sealed class SecretReadBlock
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class EmptyWorkspace : IPackageRoleLocalWorkspace
    {
        public string WorkspaceRootPath => Path.GetTempPath();
        public string GetLocalPath(string relativePath) => Path.Combine(WorkspaceRootPath, relativePath);
    }
}
