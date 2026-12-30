extern alias McpApp;
extern alias McpWorker;

using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using McpApp::Sunder.Package.Agent.Mcp;
using McpApp::Sunder.Package.Agent.Mcp.Runtime;
using McpApp::Sunder.Package.Agent.Mcp.Services;
using McpOAuthCallbackHandler = McpWorker::Sunder.Package.Agent.Mcp.Services.McpOAuthCallbackHandler;
using McpAppManagementService = McpApp::Sunder.Generated.Packages.Younics_Ai_Agent_Mcp_Services.IManagementService;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Callbacks;
using Sunder.Sdk.Services;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class McpCallbackFlowTests
{
    [Fact]
    public async Task AppModule_UsesContextCallbacksWithoutRegisteringReservedCallbackService()
    {
        using var scope = RegressionTestPackageScope.Create();
        var callbacks = new FakeCallbackClient();
        var context = new CallbackPackageContext(scope.Context, callbacks);
        using var state = new RegressionTestRpcState(workerStyleProviderBoundary: true);
        var rpc = new RegressionTestRpcClient(state, "younics.ai.agent.mcp");
        var generated = GeneratedPackageCompositionFixture.CreateGeneratedWorker(
            typeof(McpWorker::Sunder.Package.Agent.Mcp.McpToolSource).Assembly,
            context,
            rpc);
        await using var worker = generated.Lifetime;
        var registration = Assert.Single(generated.Options.Providers,
            provider => provider.ProviderId == "mcp.management");
        var descriptor = CurrentPrivateRpcDescriptors.Get("younics.ai.agent.mcp.management");
        state.Add(
            context.PackageId,
            descriptor,
            registration.Handler,
            registration.Handler,
            Noop.Instance,
            registration.ProviderId,
            context.Version);
        var services = new ServiceCollection();
        services.AddSingleton<IPackageContext>(context);
        services.AddSingleton<Sunder.Sdk.Rpc.ISunderRpcClient>(rpc);

        new McpApp::Sunder.Generated.Package.AppModule().ConfigureAppServices(services, context);

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IPackageCallbackClient));
        await using var provider = services.BuildServiceProvider();
        var gateway = provider.GetRequiredService<McpAppRuntimeGateway>();
        await gateway.AuthorizeAsync(CreateServer(), CancellationToken.None);
        Assert.Equal(McpOAuthCallbackHandler.HandlerId, callbacks.HandlerId);
    }

    [Fact]
    public async Task AppGateway_AuthorizeUsesSharedCallbackFlowAndPreservesServerParameter()
    {
        var callbacks = new FakeCallbackClient();
        using var gateway = new McpAppRuntimeGateway(new IdleManagementClient(), callbacks);
        var statusChanges = 0;
        gateway.StatusChanged += () => statusChanges++;
        var server = CreateServer();

        await gateway.AuthorizeAsync(server, CancellationToken.None);

        Assert.Equal(McpOAuthCallbackHandler.HandlerId, callbacks.HandlerId);
        Assert.Equal("remote-one", callbacks.Parameters?[McpOAuthCallbackHandler.ServerIdParameter]);
        Assert.Equal(1, callbacks.OpenCount);
        Assert.Equal(1, callbacks.StatusCount);
        Assert.Equal(1, statusChanges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserAuthorizationDependsOnTokenExchangeEvenWhenTheMcpEndpointIsUnavailable(bool validState)
    {
        using var scope = RegressionTestPackageScope.Create();
        using var http = new ProtectedMcpEndpoint();
        await using var oauth = new McpWorker::Sunder.Package.Agent.Mcp.Services.McpOAuthService(
            scope.Context, () => http);
        var server = new McpWorker::Sunder.Package.Agent.Mcp.ConfiguredMcpServerRecord
        {
            ServerId = "remote-one", DisplayName = "Remote one", EndpointUrl = "https://mcp.example/mcp",
            TransportType = McpWorker::Sunder.Package.Agent.Mcp.ConfiguredMcpTransportType.HttpSse,
            OAuthEnabled = true, OAuthClientId = "test-client",
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var redirect = new Uri("http://localhost:1455/callbacks/test-session");
        var launch = await oauth.StartAuthorizationAsync(server, "test-session", redirect, timeout.Token);
        var query = System.Web.HttpUtility.ParseQueryString(launch.Query);
        Assert.Equal(redirect.AbsoluteUri, query["redirect_uri"]);
        Assert.Equal("S256", query["code_challenge_method"]);

        var completion = await oauth.CompleteAsync("test-session", new Dictionary<string, string?>
        {
            ["code"] = "test-code", ["state"] = validState ? query["state"] : "unrelated-state", ["iss"] = "https://auth.example",
        }, timeout.Token);

        Assert.Equal(validState, completion.Success);
        Assert.Equal(validState, await oauth.HasCachedAuthorizationAsync(server.ServerId, timeout.Token));
        Assert.Equal(validState ? 1 : 0, http.TokenExchanges);
        Assert.True(http.McpPosts > 0);
    }

    [FileSystemFact(
        TestFileSystemCapability.FileSymbolicLinks,
        "MCP import-link rejection requires file symbolic links.")]
    public async Task AppGateway_ImportFileRejectsSymbolicLinkBeforeOwnerCommand()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-mcp-app-import-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var target = Path.Combine(root, "target.json");
            var link = Path.Combine(root, "linked.json");
            await File.WriteAllTextAsync(target, "{\"mcp\":{}}");
            File.CreateSymbolicLink(link, target);
            using var gateway = new McpAppRuntimeGateway(
                new IdleManagementClient(),
                new FakeCallbackClient());

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                gateway.PreviewFileAsync(link, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PairedCatalog_InitialSignalsPrecedeOneReadAndLaterChangesRefresh()
    {
        var client = new PairedCatalogClient();
        await using var gateway = new McpAppRuntimeGateway(client, loggerFactory: null);
        using var jobs = new McpSettingsJobs(new SettingsTaskQueueFixture());
        using var viewModel = new AgentMcpSettingsViewModel(gateway, jobs);

        var navigation = StartPairedNavigation(viewModel, client);
        client.Subscribe.TrySetResult();
        await client.ServersSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(client.ReadStarted.Task.IsCompleted);
        Assert.False(navigation.IsCompleted);
        client.SendStatus.TrySetResult();
        await client.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(client.StatusSentBeforeRead);
        client.FinishRead.TrySetResult();
        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(viewModel.IsRuntimeAvailable);
        Assert.Equal(1, client.ReadCount);

        client.Change.TrySetResult();
        await client.Refreshed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, client.ReadCount);
    }

    [Fact]
    public async Task PairedCatalog_ChangeDuringFirstReadIsReplayed()
    {
        var client = new PairedCatalogClient();
        await using var gateway = new McpAppRuntimeGateway(client, loggerFactory: null);
        using var jobs = new McpSettingsJobs(new SettingsTaskQueueFixture());
        using var viewModel = new AgentMcpSettingsViewModel(gateway, jobs);
        var navigation = StartPairedNavigation(viewModel, client);
        client.Subscribe.TrySetResult();
        client.SendStatus.TrySetResult();
        await client.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        client.Change.TrySetResult();
        await client.ChangeSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        client.FinishRead.TrySetResult();
        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, client.ReadCount);
    }

    [Fact]
    public async Task PairedCatalog_StalledStatusLetsReadProceedAndLateStatusRefreshes()
    {
        var client = new PairedCatalogClient();
        await using var gateway = new McpAppRuntimeGateway(client, loggerFactory: null);
        using var jobs = new McpSettingsJobs(new SettingsTaskQueueFixture());
        using var viewModel = new AgentMcpSettingsViewModel(gateway, jobs);
        var navigation = StartPairedNavigation(viewModel, client);
        client.Subscribe.TrySetResult();
        await client.ServersSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        client.FinishRead.TrySetResult();
        Assert.True(await navigation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, client.ReadCount);
        Assert.False(client.StatusSentBeforeRead);

        client.SendStatus.TrySetResult();
        await client.Refreshed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, client.ReadCount);
    }

    private static Task<bool> StartPairedNavigation(AgentMcpSettingsViewModel viewModel, PairedCatalogClient client)
    {
        Assert.Equal(0, client.Subscriptions);
        Assert.Equal(0, client.ReadCount);
        return viewModel.PrepareNavigationAsync(new("settings:younics.ai.agent.mcp", new Dictionary<string, string?>())).AsTask();
    }

    [Fact]
    public async Task AppGateway_MalformedChangeReconnectsAndShutsDownObservation()
    {
        var client = new ReconnectingManagementClient();
        var gateway = new McpAppRuntimeGateway(client, new FakeCallbackClient());
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.ServersChanged += () => changed.TrySetResult();
        try
        {
            using var activation = new CancellationTokenSource();
            gateway.Start(activation.Token);
            gateway.Start(CancellationToken.None);
            Assert.Equal(0, client.SubscriptionCount);
            var startup = gateway.ObserveAsync(CancellationToken.None);
            Assert.Same(startup, gateway.ObserveAsync(CancellationToken.None));
            await startup;
            await client.SecondSubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.True(gateway.IsOwnerStreamAvailable);
            Assert.Equal(2, client.SubscriptionCount);

            activation.Cancel();
            await gateway.ObservationTask.WaitAsync(TimeSpan.FromSeconds(3));
            await gateway.DisposeAsync();
            Assert.True(gateway.ObservationTask.IsCompletedSuccessfully);
            Assert.False(gateway.IsOwnerStreamAvailable);
        }
        finally
        {
            gateway.Dispose();
        }
    }

    private static ConfiguredMcpServerRecord CreateServer() => new()
    {
        ServerId = "remote-one",
        Name = "remote-one",
        DisplayName = "Remote one",
        IsEnabled = true,
        TransportType = ConfiguredMcpTransportType.HttpSse,
        EndpointUrl = "https://mcp.example/api",
        CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
    };

    private sealed class CallbackPackageContext(
        IPackageContext inner,
        IPackageCallbackClient callbacks) : IPackageContext
    {
        public string PackageId => inner.PackageId;
        public string Version => inner.Version;
        public string ContentRootPath => inner.ContentRootPath;
        public IPackageStorageContext Storage => inner.Storage;
        public IPackageSettings Settings => inner.Settings;
        public IPackageSecrets Secrets => inner.Secrets;
        public IPackageCallbackClient Callbacks => callbacks;
        public Sunder.Sdk.Logging.IPackageLogging Logging => inner.Logging;
    }

    private sealed class ProtectedMcpEndpoint : HttpMessageHandler
    {
        public int TokenExchanges { get; private set; }
        public int McpPosts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsoluteUri == "https://mcp.example/mcp" && request.Method == HttpMethod.Post)
            {
                McpPosts++;
                var length = request.Content!.Headers.ContentLength;
                Assert.Equal((await request.Content.ReadAsByteArrayAsync(cancellationToken)).LongLength, length);
                Assert.NotEqual(true, request.Headers.TransferEncodingChunked);
            }
            var response = request.RequestUri!.AbsoluteUri switch
            {
                "https://mcp.example/mcp" when request.Headers.Authorization is null => Challenge(),
                "https://mcp.example/mcp" => new(HttpStatusCode.ServiceUnavailable),
                "https://mcp.example/.well-known/oauth-protected-resource" => Json(new
                {
                    resource = "https://mcp.example/mcp", authorization_servers = new[] { "https://auth.example" },
                }),
                "https://auth.example/.well-known/oauth-authorization-server" => Json(new
                {
                    issuer = "https://auth.example", authorization_endpoint = "https://auth.example/authorize",
                    token_endpoint = "https://auth.example/token", response_types_supported = new[] { "code" },
                    code_challenge_methods_supported = new[] { "S256" },
                }),
                "https://auth.example/token" when request.Method == HttpMethod.Post => Exchange(),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            return response;
        }

        private static HttpResponseMessage Challenge()
        {
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.ParseAdd("Bearer resource_metadata=\"https://mcp.example/.well-known/oauth-protected-resource\"");
            return response;
        }

        private HttpResponseMessage Exchange()
        {
            TokenExchanges++;
            return Json(new { access_token = "test-token", token_type = "Bearer", expires_in = 3600 });
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private sealed class FakeCallbackClient : IPackageCallbackClient
    {
        public bool IsAvailable => true;
        public string? HandlerId { get; private set; }
        public IReadOnlyDictionary<string, string>? Parameters { get; private set; }
        public int OpenCount { get; private set; }
        public int StatusCount { get; private set; }

        public ValueTask<PackageCallbackSessionStatus> StartAsync(
            string callbackHandlerId,
            IReadOnlyDictionary<string, string>? parameters = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HandlerId = callbackHandlerId;
            Parameters = parameters;
            return ValueTask.FromResult(Status(PackageCallbackSessionState.Pending));
        }

        public ValueTask<PackageCallbackSessionStatus> GetStatusAsync(
            string callbackSessionId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StatusCount++;
            return ValueTask.FromResult(Status(PackageCallbackSessionState.Completed));
        }

        public ValueTask<bool> CancelAsync(
            string callbackSessionId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(false);
        }

        public ValueTask<PackageCallbackSessionStatus> WaitForCompletionAsync(
            string callbackSessionId,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => GetStatusAsync(callbackSessionId, cancellationToken);

        public ValueTask OpenLaunchUriAsync(Uri launchUri, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OpenCount++;
            return ValueTask.CompletedTask;
        }

        private static PackageCallbackSessionStatus Status(PackageCallbackSessionState state)
            => new(
                "younics.ai.agent.mcp",
                McpOAuthCallbackHandler.HandlerId,
                "mcp-session",
                state,
                "MCP OAuth status.",
                new Uri("https://mcp.example/authorize"),
                DateTimeOffset.UtcNow.AddMinutes(5));
    }

    private class ManagementClientStub : McpAppManagementService
    {
        public virtual ValueTask<SunderContent> PairedCatalogAsync(CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> SaveDraftAsync(SunderContent draft, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> DeleteDraftAsync(SunderContent draft, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> PreviewDraftsAsync(SunderContent document, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask<SunderContent> ApplyDraftsAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default) => Unavailable();
        public ValueTask DiscardDraftsAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public virtual ValueTask<SunderContent> CatalogAsync(
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> DocumentAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> PresentationAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> InitializeAsync(
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> SaveAsync(
            SunderContent configurationDocument,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> DeleteAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> PreviewCommonAsync(
            CancellationToken cancellationToken = default)
            => Unavailable();

        public ValueTask<SunderContent> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
            => Unavailable();
        public ValueTask DiscardImportAsync(Guid id, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
        public virtual ValueTask<SunderContent> PreviewDocumentAsync(
            SunderContent document,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> DiscoverAsync(
            string serverId,
            bool reconnect,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> DisconnectAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual ValueTask<SunderContent> ClearAuthorizationAsync(
            string serverId,
            CancellationToken cancellationToken = default)
            => Unavailable();

        public virtual async IAsyncEnumerable<McpChanged> ChangesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }

        private static ValueTask<SunderContent> Unavailable()
            => ValueTask.FromException<SunderContent>(new NotSupportedException());
    }

    private sealed class IdleManagementClient : ManagementClientStub;

    private sealed class PairedCatalogClient : ManagementClientStub
    {
        internal TaskCompletionSource Subscribe { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ServersSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SendStatus { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FinishRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Change { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ChangeSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Refreshed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _statusSent;
        internal bool StatusSentBeforeRead;
        internal int Subscriptions;
        internal int ReadCount;

        public override async IAsyncEnumerable<McpChanged> ChangesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Subscriptions);
            await Subscribe.Task.WaitAsync(cancellationToken);
            yield return new(McpChangeKind.Servers);
            ServersSent.TrySetResult();
            await SendStatus.Task.WaitAsync(cancellationToken);
            _statusSent = true;
            yield return new(McpChangeKind.Status);
            await Change.Task.WaitAsync(cancellationToken);
            yield return new(McpChangeKind.Status);
            ChangeSent.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public override async ValueTask<SunderContent> PairedCatalogAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref ReadCount) == 1)
            {
                StatusSentBeforeRead = _statusSent;
                ReadStarted.TrySetResult();
                await FinishRead.Task.WaitAsync(cancellationToken);
            }
            else Refreshed.TrySetResult();
            return McpManagementContent.Create(new McpProjection(Servers: []), "mcp-projection.json");
        }
    }

    private sealed class ReconnectingManagementClient : ManagementClientStub
    {
        private int _subscriptionCount;

        internal int SubscriptionCount => Volatile.Read(ref _subscriptionCount);
        internal TaskCompletionSource SecondSubscriptionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async IAsyncEnumerable<McpChanged> ChangesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var subscription = Interlocked.Increment(ref _subscriptionCount);
            yield return new McpChanged(McpChangeKind.Servers);
            if (subscription == 1)
            {
                yield return new McpChanged((McpChangeKind)int.MaxValue);
                yield break;
            }

            SecondSubscriptionStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class Noop : IDisposable
    {
        internal static Noop Instance { get; } = new();
        public void Dispose() { }
    }
}
