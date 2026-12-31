extern alias SkillsWorker;
extern alias SubagentsWorker;
extern alias BuilderWorker;
extern alias McpWorker;
extern alias MemoryWorker;
extern alias AgentApp;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sunder.Package.Agent.Contracts.Contracts;
using AgentApp::Sunder.Package.Agent.Contracts.Models;
using McpWorker::Sunder.Package.Agent.Mcp.Runtime;
using McpWorker::Sunder.Package.Agent.Mcp.Services;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic.Runtime;
using MemoryWorker::Sunder.Package.Agent.Memory.Semantic.Services;
using IAgentOwnerRuntimeProvider = AgentApp::Sunder.Generated.Packages.Younics_Ai_Agent_Services.IAgentRuntimeService;
using Sunder.Package.Agent.Protocol;
using AgentApp::Sunder.Package.Agent.Runtime;
using WorkerRuntime = Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Worker;
using System.Reflection;
using System.Text.Json;
using Xunit;
using BuilderRuntimeService = BuilderWorker::Sunder.Package.Agent.Builder.BuilderRuntimeService;
using IEmbeddingProviderService = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Embedding_Provider.IEmbeddingProviderService;
using IRuntimeCatalogService = MemoryWorker::Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Runtime_Catalog.IRuntimeCatalogService;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using SkillOwnerJson = SkillsWorker::Sunder.Package.Agent.Skills.Runtime.OwnerJson;
using SkillOwnerOperationException = SkillsWorker::Sunder.Package.Agent.Skills.Runtime.SkillOwnerOperationException;
using SubagentOwnerJson = SubagentsWorker::Sunder.Package.Agent.Subagents.Runtime.SubagentOwnerJson;

namespace Sunder.Package.Agent.Tests;

public sealed class OwnerRpcFaultMappingTests
{
    private const string UnexpectedMessage = "unexpected-provider-secret-canary";

    [Fact]
    public async Task OwnerAdapters_MapOnlyExplicitDomainExceptions()
    {
        var unexpected = new InvalidOperationException(UnexpectedMessage);

        Assert.False(SkillOwnerJson.ShouldMap(unexpected));
        Assert.False(SubagentOwnerJson.ShouldMap(unexpected));
        Assert.True(SkillOwnerJson.ShouldMap(new SkillOwnerOperationException("expected")));
        Assert.True(SubagentOwnerJson.ShouldMap(new SubagentOwnerOperationException("expected")));

        using var package = RegressionTestPackageScope.Create();
        var builderContext = new Sunder.Package.Agent.TestSupport.TestPackageContext(package.Context.PackageId,
            package.RootPath, storage: package.Context.Storage)
        {
            DevelopmentToolchain = new("11.0.101", "24.22.1", "11.19.1"),
        };
        await using var builder = new BuilderRuntimeService(builderContext);
        var builderRegistration = builder.CreateSunderRpcProviderRegistration();

        var builderAuthored = await Assert.ThrowsAsync<SunderRpcException>(() => InvokeAsync(
            "younics.sunder.package.maker",
            builder,
            builderRegistration,
            "inspect",
            "\"\""));
        Assert.Equal(SunderRpcErrorKind.Domain, builderAuthored.Error.Kind);
        Assert.Equal("agent.builder.invalid-request", builderAuthored.Error.Code);
        Assert.DoesNotContain(UnexpectedMessage, builderAuthored.Error.Message, StringComparison.Ordinal);

        var builderBackendId = await builder.GetBackendIdAsync();
        var builderMissing = await Assert.ThrowsAsync<SunderRpcException>(() => InvokeAsync(
            "younics.sunder.package.maker",
            builder,
            builderRegistration,
            "get-job",
            JsonSerializer.Serialize(new { jobId = "absent-job", expectedBackendId = builderBackendId })));
        Assert.Equal("agent.builder.job-not-found", builderMissing.Error.Code);
        Assert.Equal(SunderRpcErrorKind.Domain, builderMissing.Error.Kind);

        await using var runtimeCatalogs = new FakeServiceCatalog<IRuntimeCatalogService>(
            CurrentPublicRpcDescriptors.Get(RegressionTestBindings.RuntimeCatalog));
        await using var embeddings = new FakeServiceCatalog<IEmbeddingProviderService>(
            CurrentPublicRpcDescriptors.Get(RegressionTestBindings.EmbeddingProviders));
        var runtimeCatalog = ThrowingBusinessService.Create<IRuntimeCatalogService>(unexpected);
        runtimeCatalogs.Add(runtimeCatalog);
        using var store = new MemoryLocalStore(package.Context);
        var settings = new MemorySemanticSettingsService(package.Context);
        using var resolver = new SemanticModelRuntimeResolver(runtimeCatalogs, embeddings, settings);
        var metrics = new SemanticMemoryMetricsService();
        var retrieval = new SemanticMemoryRetrievalBackend(store, resolver, settings);
        await using var indexing = new SemanticMemoryIndexingBackgroundService(store, resolver, settings, retrieval, metrics);
        var memory = new MemoryInspectorService(store, retrieval, indexing, resolver, metrics);
        var memoryRegistration = memory.CreateSunderRpcProviderRegistration();

        ThrowingBusinessService.Set(runtimeCatalog, new MemoryInspectorOperationException("expected"));
        var memoryAuthored = await Assert.ThrowsAsync<SunderRpcException>(() => InvokeAsync(
            "younics.ai.agent.memory.semantic",
            memory,
            memoryRegistration,
            "sessions",
            "{}"));
        Assert.Equal(SunderRpcErrorKind.Domain, memoryAuthored.Error.Kind);
        Assert.Equal("memory.semantic.operation-failed", memoryAuthored.Error.Code);
        Assert.Equal("expected", memoryAuthored.Error.Message);
        Assert.DoesNotContain(UnexpectedMessage, memoryAuthored.Error.Message, StringComparison.Ordinal);

        ThrowingBusinessService.Set(runtimeCatalog, unexpected);
        Assert.Same(unexpected, await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeAsync(
            "younics.ai.agent.memory.semantic",
            memory,
            memoryRegistration,
            "sessions",
            "{}")));

        var mcpCatalog = new McpServerCatalogService(package.Context);
        var mcpEditor = new McpSettingsEditorService(mcpCatalog);
        await using var mcpConnections = new McpClientConnectionManager(NullLoggerFactory.Instance);
        var mcpConnectionService = new McpServerConnectionService(mcpCatalog, mcpConnections, oauthService: null);
        await using var mcpConfiguration = new McpConfigurationCoordinator(
            new McpEcosystemConfigurationImporter(mcpCatalog),
            syncService: null);
        var mcp = new McpManagementService(
            mcpCatalog,
            mcpEditor,
            mcpConfiguration,
            mcpConnectionService,
            new McpOAuthCoordinator(oauthService: null, mcpConnections));
        var mcpFailure = await Assert.ThrowsAsync<SunderRpcException>(() => InvokeAsync(
            "younics.ai.agent.mcp",
            mcp,
            mcp.CreateSunderRpcProviderRegistration(),
            "delete",
            "\"\""));
        Assert.Equal(SunderRpcErrorKind.Domain, mcpFailure.Error.Kind);
        Assert.Equal("mcp.management.failed", mcpFailure.Error.Code);
        Assert.DoesNotContain(UnexpectedMessage, mcpFailure.Error.Message, StringComparison.Ordinal);

        static async Task InvokeAsync(
            string packageId,
            object implementation,
            SunderWorkerProviderRegistration registration,
            string method,
            string json)
        {
            using var state = new RegressionTestRpcState();
            state.AddGenerated(packageId, implementation, registration, NoOpLifetime.Instance, registration.ProviderId);
            var rpc = new RegressionTestRpcClient(state, packageId);
            var endpoint = Assert.Single((await rpc.DiscoverAsync(registration.ContractId)).Providers).Endpoint;
            await using var scope = await rpc.CreateCallScopeAsync();
            using var document = JsonDocument.Parse(json);
            await scope.InvokeAsync(
                endpoint,
                Assert.Single(CurrentPrivateRpcDescriptors.Get(registration.ContractId).Services).ServiceId,
                method,
                document.RootElement.Clone());
        }
    }

    private class ThrowingBusinessService : DispatchProxy
    {
        private Exception _error = null!;

        public ThrowingBusinessService() { }

        internal static T Create<T>(Exception error) where T : class
        {
            var service = Create<T, ThrowingBusinessService>();
            Set(service, error);
            return service;
        }

        internal static void Set(object service, Exception error)
            => ((ThrowingBusinessService)service)._error = error;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
            => throw _error;
    }

    private sealed class NoOpLifetime : IDisposable
    {
        internal static NoOpLifetime Instance { get; } = new();

        public void Dispose() { }
    }

    [Fact]
    public void ExtensionOwnerMappings_PreserveOnlyAuthoredDomainMessages()
    {
        var skills = SkillOwnerJson.Map(new SkillOwnerOperationException("expected skills failure"));
        var subagents = SubagentOwnerJson.Map(
            new SubagentOwnerOperationException("expected subagents failure"));

        Assert.Equal(SunderRpcErrorKind.Domain, skills.Error.Kind);
        Assert.Equal("skills.owner.operation-failed", skills.Error.Code);
        Assert.Equal("expected skills failure", skills.Error.Message);
        Assert.DoesNotContain(UnexpectedMessage, skills.Error.Message, StringComparison.Ordinal);
        Assert.Equal(SunderRpcErrorKind.Domain, subagents.Error.Kind);
        Assert.Equal("subagents.owner.operation-failed", subagents.Error.Code);
        Assert.Equal("expected subagents failure", subagents.Error.Message);
        Assert.DoesNotContain(UnexpectedMessage, subagents.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PairedProfiles_ReadFreshOwnerStateAfterEveryMutation()
    {
        await using var boundary = new AgentOwnerBoundary();
        await using var gateway = new AgentAppRuntimeGateway(boundary.Client, boundary.Resources);
        AgentApp::Sunder.Generated.Packages.Younics_Ai_Agent_Services.IAgentProfileService profiles = gateway;
        var initial = await profiles.ListProfilesAsync();
        var created = await profiles.CreateProfileAsync("Paired agent");
        Assert.Equal(initial.Count + 1, (await profiles.ListProfilesAsync()).Count);
        await profiles.SaveProfileAsync(created.ProfileId, "Shared profile", "Updated", null,
            null, null, null, null);
        Assert.Equal("Shared profile", (await profiles.GetProfileAsync(created.ProfileId))?.DisplayName);
        Assert.Equal("Updated", boundary.Services.GetRequiredService<AgentProfileService>()
            .GetProfile(created.ProfileId)?.Description);
        await profiles.DeleteProfileAsync(created.ProfileId);
        Assert.Null(await profiles.GetProfileAsync(created.ProfileId));
        Assert.Equal(initial.Count, (await profiles.ListProfilesAsync()).Count);
    }

    [Fact]
    public async Task WorkspaceCommand_ChecksPathsOnHostBeforeChangingAnyWorkspaceState()
    {
        await using var boundary = new AgentOwnerBoundary();
        using var files = RegressionTestPackageScope.Create();
        var file = Path.Combine(files.RootPath, "reference.md");
        await File.WriteAllTextAsync(file, "Reference");
        var workspace = (await boundary.Client.ExecuteWorkspaceCommandAsync(
            new(AgentWorkspaceCommandKind.Create, DisplayName: "Initial"), default)).Workspace!;
        var id = workspace.WorkspaceId;
        var store = boundary.Services.GetRequiredService<AgentWorkspaceService>();
        var notifications = 0;
        store.WorkspacesChanged += () => notifications++;
        Task<AgentWorkspaceCommandResult> Save(string folder, string document)
            => boundary.Client.ExecuteWorkspaceCommandAsync(new(AgentWorkspaceCommandKind.Save, id, "Shared",
                Paths: [new("folder", id, folder, true, 0, default, default)],
                Documents: [new("doc", id, document, 0, default, default)], ExecutionTargetId: "local"), default).AsTask();

        foreach (var (folder, document) in new[]
        {
            (file, file), (files.RootPath, files.RootPath), (".", file), (files.RootPath, "relative.md"),
            (files.RootPath, file + ".missing"), (files.RootPath + ".missing", file), (" ", file),
        })
        {
            var failure = await AssertOperationFailedAsync(() => Save(folder, document));
            Assert.DoesNotContain(files.RootPath, failure.Error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(0, notifications);
        Assert.Equal("Initial", store.GetWorkspace(id)?.DisplayName);
        Assert.Empty(store.ListBindings(id));
        var saved = (await Save("~", file)).Workspace!;
        Assert.Equal(1, notifications);
        Assert.Equal(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), Assert.Single(saved.Paths).HostPath);
        Assert.Equal(file, Assert.Single(saved.Documents).FilePath);
        Assert.Equal("local", Assert.Single(store.ListBindings(id)).ContributionId);
    }

    [Fact]
    public async Task AgentOwnerWorkerBoundary_MapsExpectedServiceRejectionsAndRemainsActive()
    {
        await using var boundary = new AgentOwnerBoundary();

        _ = await AssertOperationFailedAsync(async () =>
            _ = await boundary.Client.ExecuteProfileCommandAsync(
                new AgentProfileCommand(
                    AgentProfileCommandKind.Save,
                    ProfileId: "missing-profile",
                    DisplayName: "Missing"),
                CancellationToken.None));

        _ = await AssertOperationFailedAsync(async () =>
            _ = await boundary.Client.ExecuteWorkspaceCommandAsync(
                new AgentWorkspaceCommand(
                    AgentWorkspaceCommandKind.Save,
                    WorkspaceId: "missing-workspace",
                    DisplayName: "Missing"),
                CancellationToken.None));

        var firstWorkspaceResult = await boundary.Client.ExecuteWorkspaceCommandAsync(
            new AgentWorkspaceCommand(AgentWorkspaceCommandKind.Create, DisplayName: "First"),
            CancellationToken.None);
        var firstWorkspace = Assert.IsType<AgentWorkspaceRecord>(firstWorkspaceResult.Workspace);
        var secondWorkspaceResult = await boundary.Client.ExecuteWorkspaceCommandAsync(
            new AgentWorkspaceCommand(AgentWorkspaceCommandKind.Create, DisplayName: "Second"),
            CancellationToken.None);
        var secondWorkspace = Assert.IsType<AgentWorkspaceRecord>(secondWorkspaceResult.Workspace);

        _ = await AssertOperationFailedAsync(async () =>
            _ = await boundary.Client.ExecuteSessionCommandAsync(
                new AgentSessionCommand(
                    AgentSessionCommandKind.Create,
                    Title: "Invalid workspace",
                    WorkspaceId: "missing-workspace"),
                CancellationToken.None));

        var sessionResult = await boundary.Client.ExecuteSessionCommandAsync(
            new AgentSessionCommand(
                AgentSessionCommandKind.Create,
                Title: "Session",
                WorkspaceId: firstWorkspace.WorkspaceId),
            CancellationToken.None);
        var session = Assert.IsType<AgentSessionRecord>(sessionResult.Session?.Session);

        _ = await AssertOperationFailedAsync(async () =>
            _ = await boundary.Client.ExecuteRunCommandAsync(
                new AgentRunCommand(
                    AgentRunCommandKind.Start,
                    session.SessionId,
                    ProfileId: "profile",
                    UserMessage: "Expired upload",
                    WorkspaceId: firstWorkspace.WorkspaceId,
                    AttachmentHandles: [new("missing-transfer")],
                    UserTurnId: Guid.NewGuid()),
                CancellationToken.None));

        _ = await AssertOperationFailedAsync(async () =>
            _ = await boundary.Client.ExecuteSessionCommandAsync(
                new AgentSessionCommand(
                    AgentSessionCommandKind.Update,
                    Session: session with { WorkspaceId = secondWorkspace.WorkspaceId }),
                CancellationToken.None));

        _ = await AssertOperationFailedAsync(async () =>
            _ = await boundary.Client.ExecuteRunCommandAsync(
                new AgentRunCommand(
                    AgentRunCommandKind.Start,
                    session.SessionId,
                    ProfileId: "profile",
                    UserMessage: "Wrong workspace",
                    WorkspaceId: secondWorkspace.WorkspaceId,
                    UserTurnId: Guid.NewGuid()),
                CancellationToken.None));

        using (boundary.Services.GetRequiredService<AgentSessionDeletionFence>()
                   .Enter([session.SessionId], firstWorkspace.WorkspaceId))
        {
            _ = await AssertOperationFailedAsync(async () =>
                _ = await boundary.Client.ExecuteSessionCommandAsync(
                    new AgentSessionCommand(
                        AgentSessionCommandKind.Create,
                        Title: "Deletion race",
                        WorkspaceId: firstWorkspace.WorkspaceId),
                    CancellationToken.None));
            _ = await AssertOperationFailedAsync(async () =>
                _ = await boundary.Client.ExecuteRunCommandAsync(
                    new AgentRunCommand(
                        AgentRunCommandKind.Start,
                        session.SessionId,
                        ProfileId: "profile",
                        UserMessage: "Deletion race",
                        WorkspaceId: firstWorkspace.WorkspaceId,
                        UserTurnId: Guid.NewGuid()),
                    CancellationToken.None));
        }

        var dashboard = await boundary.Client.GetDashboardAsync(
            new AgentDashboardRequest(),
            CancellationToken.None);
        Assert.Contains(dashboard.Workspaces, item => item.WorkspaceId == firstWorkspace.WorkspaceId);
    }

    [Fact]
    public async Task AgentOwnerWorkerBoundary_CatalogDependencyFailureDoesNotFaultAgent()
    {
        await using var boundary = new AgentOwnerBoundary(new SunderRpcException(new(
            SunderRpcErrorKind.Unavailable, "rpc.provider.handler-fault", UnexpectedMessage,
            SunderRpcDispatchState.PossiblyDispatched, SunderRpcRetrySafety.Unsafe)));
        var exception = await AssertOperationFailedAsync(async () =>
            _ = await boundary.Client.GetCatalogAsync(new AgentCatalogRequest(), CancellationToken.None));
        Assert.DoesNotContain(UnexpectedMessage, exception.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentOwnerWorkerBoundary_LeavesUnknownFailuresGenericWithoutMessageLeak()
    {
        await using var boundary = new AgentOwnerBoundary(new InvalidOperationException(UnexpectedMessage));

        var exception = await Assert.ThrowsAsync<SunderRpcException>(async () =>
            _ = await boundary.Client.GetCatalogAsync(
                new AgentCatalogRequest(),
                CancellationToken.None));

        Assert.True(exception.IsHandlerFailure);
        Assert.Equal(SunderRpcErrorKind.Unavailable, exception.Error.Kind);
        Assert.Equal("rpc.provider.handler-fault", exception.Error.Code);
        Assert.Equal("The provider could not complete this request.", exception.Error.Message);
        Assert.Equal(SunderRpcDispatchState.PossiblyDispatched, exception.Error.DispatchState);
        Assert.False(SunderRpcException.HasTrustedNoDispatchEvidence(exception));
        Assert.Null(exception.Error.Details);
        Assert.DoesNotContain(UnexpectedMessage, exception.Error.Message, StringComparison.Ordinal);

        var missingContent = await Assert.ThrowsAsync<SunderRpcException>(async () =>
            _ = await boundary.Resources.DownloadAttachmentAsync(
                new AgentAttachmentMetadata(
                    Guid.NewGuid(),
                    UnexpectedMessage,
                    "application/octet-stream",
                    AgentAttachmentKind.Binary,
                    1,
                    new string('0', 64), // Valid metadata reaches the missing-content provider path.
                    "missing-content",
                    IsText: false,
                    WasTruncated: false),
                CancellationToken.None));
        Assert.True(missingContent.IsHandlerFailure);
        Assert.DoesNotContain(UnexpectedMessage, missingContent.Error.Message, StringComparison.Ordinal);

        var dashboard = await boundary.Client.GetDashboardAsync(
            new AgentDashboardRequest(),
            CancellationToken.None);
        Assert.NotNull(dashboard);
    }

    private static async Task<SunderRpcException> AssertOperationFailedAsync(Func<Task> operation)
    {
        var exception = await Assert.ThrowsAsync<SunderRpcException>(operation);
        Assert.Equal(SunderRpcErrorKind.Domain, exception.Error.Kind);
        Assert.Equal("agent.owner.operation-failed", exception.Error.Code);
        return exception;
    }

    private sealed class AgentOwnerBoundary : IAsyncDisposable
    {
        private readonly RegressionTestPackageScope _scope = RegressionTestPackageScope.Create();
        private readonly RegressionTestExtensionCatalog _catalog = new(workerStyleProviderBoundary: true);
        private readonly FakeServiceCatalog<AgentServices.ISelectableCapabilityProviderService>? _faultCatalog;
        private readonly AgentProfileService? _faultProfiles;

        public AgentOwnerBoundary(Exception? catalogFailure = null)
        {
            Services = RegressionTestRuntime.Create(_scope.Context, _catalog);
            var owner = Services.GetRequiredService<WorkerRuntime.AgentOwnerRuntimeProvider>();
            if (catalogFailure is not null)
            {
                // Substitute only the business dependency. The public owner call
                // still crosses the real generated provider/handler and broker.
                _faultCatalog = new(CurrentPublicRpcDescriptors.Get(RegressionTestBindings.SelectableCapabilityProviders));
                _faultCatalog.Add(ThrowingBusinessService.Create<AgentServices.ISelectableCapabilityProviderService>(catalogFailure));
                _faultProfiles = ActivatorUtilities.CreateInstance<AgentProfileService>(Services, _faultCatalog);
                var handler = ActivatorUtilities.CreateInstance<WorkerRuntime.AgentCatalogHandler>(Services, _faultProfiles);
                owner = ActivatorUtilities.CreateInstance<WorkerRuntime.AgentOwnerRuntimeProvider>(
                    Services, handler, Deferred<WorkerRuntime.AgentHistorySearchHandler>(),
                    Deferred<WorkerRuntime.AgentHistoryStateHandler>(), Deferred<WorkerRuntime.AgentHistoryCommandHandler>(),
                    Deferred<WorkerRuntime.AgentHistoryStatusStream>());
            }
            Client = _catalog.AddOwnerRuntimeProvider(owner);
            Resources = new AgentOwnerResources(
                _catalog.GetServiceProviders<IAgentOwnerRuntimeProvider>(),
                _catalog.RpcForCaller("younics.ai.agent"));
        }

        public RegressionTestRuntime Services { get; }

        public RegressionTestExtensionCatalog Catalog => _catalog;

        public IAgentOwnerRuntimeProvider Client { get; }
        public AgentOwnerResources Resources { get; }

        private Lazy<T> Deferred<T>() where T : notnull => new(Services.GetRequiredService<T>);

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_faultProfiles is not null) await _faultProfiles.DisposeAsync();
                await Services.DisposeAsync();
            }
            finally
            {
                if (_faultCatalog is not null) await _faultCatalog.DisposeAsync();
                _catalog.Dispose();
                _scope.Dispose();
            }
        }
    }
}
