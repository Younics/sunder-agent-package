extern alias AgentApp;

using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using AgentApp::Sunder.Package.Agent.PackageViews;
using AgentAppServiceIdentity = AgentApp::Sunder.Package.Agent.Contracts.Models.AgentServiceIdentity;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.TestSupport;
using AppServices = AgentApp::Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Agent.Tests;

public sealed class WorkspaceEditorFailureContainmentTests
{
    [Fact]
    public async Task BackgroundDiscovery_KeepsUnchangedAndEditedSectionsReadyAndOnlyReplacesChangedContent()
    {
        static AgentEditorSection TextSection(string value) => new("edited", "Edited settings", null,
            [new("text", "Text", AgentEditorFieldKind.Text, Value: value)]);
        var edited = new ScriptedWorkspaceEditorContributor("local", "edited", "Edited settings");
        edited.EnqueueDiscovery(_ => ValueTask.FromResult<IReadOnlyList<AgentEditorSection>>([TextSection("original")]));
        var healthy = new ScriptedWorkspaceEditorContributor("local", "healthy", "Healthy settings");
        var changing = new ScriptedWorkspaceEditorContributor("local", "changing", "Changing settings");
        using var host = await EditorTestHost.CreateAsync((edited, "edited.package"), (healthy, "healthy.package"), (changing, "changing.package"));
        var oldSection = host.ViewModel.EditorSections.Single(section => section.SectionId == "edited");
        var oldHealthy = host.ViewModel.EditorSections.Single(section => section.SectionId == "healthy");
        var text = Assert.IsType<AgentEditorTextFieldViewModel>(Assert.Single(oldSection.Fields));
        text.Value = "unsaved";
        var busy = false;
        host.ViewModel.PropertyChanged += (_, _) => busy |= host.ViewModel.IsBusy;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        edited.EnqueueDiscovery(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return [TextSection("upstream change")];
        });
        changing.EnqueueDiscovery(_ => ValueTask.FromResult<IReadOnlyList<AgentEditorSection>>(
            [new("changing", "Updated settings", null, [])]));
        var previousRefresh = host.ViewModel.CurrentEditorSectionRefresh;
        try
        {
            using var discoveryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // Initialization can finish before the catalog observer takes its
            // initial snapshot. Publish after that cursor so this is a change,
            // not just a provider already present in the observer's snapshot.
            await host.EditorCatalogWatching.WaitAsync(discoveryDeadline.Token);
            host.Catalog.AddProvider(RegressionTestAppBindings.WorkspaceEditors,
                new ScriptedWorkspaceEditorContributor("other-target", "irrelevant", "Irrelevant settings"));
            await entered.Task.WaitAsync(discoveryDeadline.Token);
            await WaitUntilAsync(() => !ReferenceEquals(previousRefresh, host.ViewModel.CurrentEditorSectionRefresh));
            Assert.False(host.ViewModel.IsBusy);
            Assert.Equal("Ready", host.ViewModel.DetailPhase.ToString());
            text.Value = "edited while refreshing";
            host.ViewModel.IsCompactLayout = true;
            host.ViewModel.IsCompactLayout = false;
            release.TrySetResult();
            await host.ViewModel.CurrentEditorSectionRefresh.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Same(oldSection, host.ViewModel.EditorSections.Single(section => section.SectionId == "edited"));
            Assert.Same(oldHealthy, host.ViewModel.EditorSections.Single(section => section.SectionId == "healthy"));
            Assert.Equal("edited while refreshing", text.Value);
            Assert.True(host.ViewModel.EditorSections.Any(section => section.Title == "Updated settings"),
                $"Sections: {string.Join(", ", host.ViewModel.EditorSections.Select(section => section.Title))}; discovery calls: {changing.DiscoveryCount}; phase: {host.ViewModel.DetailPhase}");
            Assert.False(busy);

            await host.ViewModel.SaveWorkspaceCommand.ExecuteAsync(null);
            using var afterSaveDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var beforeExternalChange = host.ViewModel.CurrentEditorSectionRefresh;
            await beforeExternalChange.WaitAsync(afterSaveDeadline.Token);
            var externalDiscoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseExternalDiscovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            edited.EnqueueDiscovery(async cancellationToken =>
            {
                externalDiscoveryEntered.TrySetResult();
                await releaseExternalDiscovery.Task.WaitAsync(cancellationToken);
                return [TextSection("external change after save")];
            });
            try
            {
                host.Catalog.AddProvider(RegressionTestAppBindings.WorkspaceEditors,
                    new ScriptedWorkspaceEditorContributor("other-target", "after-save", "Irrelevant settings"));
                await externalDiscoveryEntered.Task.WaitAsync(afterSaveDeadline.Token);
                // Capture this refresh while the provider is blocked, then read
                // the observable collection only after reconciliation completes.
                var externalRefresh = host.ViewModel.CurrentEditorSectionRefresh;
                while (ReferenceEquals(beforeExternalChange, externalRefresh))
                {
                    await Task.Delay(10, afterSaveDeadline.Token);
                    externalRefresh = host.ViewModel.CurrentEditorSectionRefresh;
                }
                releaseExternalDiscovery.TrySetResult();
                await externalRefresh.WaitAsync(afterSaveDeadline.Token);
                var updatedSection = Assert.Single(host.ViewModel.EditorSections, section => section.SectionId == "edited");
                var updatedText = Assert.Single(updatedSection.Fields.OfType<AgentEditorTextFieldViewModel>());
                Assert.Equal("external change after save", updatedText.Value);
            }
            finally { releaseExternalDiscovery.TrySetResult(); }
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task DiscoveryRuntimeFailure_KeepsHealthySectionAndLoadedContribution_ThenRetryReplacesError()
    {
        var failing = new ScriptedWorkspaceEditorContributor("local", "local-settings", "Local settings");
        failing.EnqueueDiscovery(_ => ValueTask.FromException<IReadOnlyList<AgentEditorSection>>(
            RuntimeFailure("runtime.editor.discovery", "discovery-123")));
        var healthy = new ScriptedWorkspaceEditorContributor("local", "healthy-settings", "Healthy settings");
        using var host = await EditorTestHost.CreateAsync(
            (failing, "local.package"),
            (healthy, "healthy.package"));

        var error = Assert.Single(host.ViewModel.EditorSections, static section => section.IsError);
        Assert.Equal("Healthy settings", Assert.Single(host.ViewModel.EditorSections, static section => !section.IsError).Title);
        Assert.Contains("runtime.editor.discovery", error.DiagnosticText, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive runtime detail", error.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(2, (await host.Catalog.WorkspaceEditors.ListAsync()).Providers.Count);

        error.RetryCommand!.Execute(null);
        await host.ViewModel.CurrentEditorSectionRetry.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.DoesNotContain(host.ViewModel.EditorSections, static section => section.IsError);
        Assert.Contains(host.ViewModel.EditorSections, section => section.Title == "Local settings");
        Assert.Contains(host.ViewModel.EditorSections, section => section.Title == "Healthy settings");
        Assert.Equal(2, failing.DiscoveryCount);
    }

    [Fact]
    public async Task SaveRuntimeFailure_UpdatesOnlyFailedSection_SavesHealthySection_AndRetrySucceeds()
    {
        var failing = new ScriptedWorkspaceEditorContributor("local", "local-settings", "Local settings");
        failing.EnqueueSave(_ => ValueTask.FromException<AgentEditorSaveResult>(
            RuntimeFailure("runtime.editor.save", "save-456")));
        var healthy = new ScriptedWorkspaceEditorContributor("local", "healthy-settings", "Healthy settings");
        using var host = await EditorTestHost.CreateAsync(
            (failing, "local.package"),
            (healthy, "healthy.package"));
        var healthySection = Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Healthy settings");

        await host.ViewModel.SaveWorkspaceCommand.ExecuteAsync(null);

        var error = Assert.Single(host.ViewModel.EditorSections, static section => section.IsError);
        Assert.Contains("runtime.editor.save", error.DiagnosticText, StringComparison.Ordinal);
        Assert.Same(healthySection, Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Healthy settings"));
        Assert.Equal(1, failing.SaveCount);
        Assert.Equal(1, healthy.SaveCount);

        error.RetryCommand!.Execute(null);
        await host.ViewModel.CurrentEditorSectionRetry.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.DoesNotContain(host.ViewModel.EditorSections, static section => section.IsError);
        Assert.Contains(host.ViewModel.EditorSections, section => section.Title == "Local settings");
        Assert.Same(healthySection, Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Healthy settings"));
        Assert.Equal(2, failing.SaveCount);
    }

    [Fact]
    public async Task FieldRefreshRuntimeFailure_UpdatesOnlyOwningSection_AndRetryRehydratesIt()
    {
        var failing = new ScriptedWorkspaceEditorContributor("local", "local-settings", "Local settings");
        failing.EnqueueDiscovery(_ => ValueTask.FromResult<IReadOnlyList<AgentEditorSection>>(
            [CreateRefreshSection("local-settings", "Local settings", "first")]));
        failing.EnqueueDiscovery(_ => ValueTask.FromException<IReadOnlyList<AgentEditorSection>>(
            RuntimeFailure("runtime.editor.refresh", "refresh-789")));
        failing.EnqueueDiscovery(_ => ValueTask.FromResult<IReadOnlyList<AgentEditorSection>>(
            [CreateRefreshSection("local-settings", "Local settings", "second")]));
        var healthy = new ScriptedWorkspaceEditorContributor("local", "healthy-settings", "Healthy settings");
        using var host = await EditorTestHost.CreateAsync(
            (failing, "local.package"),
            (healthy, "healthy.package"));
        var healthySection = Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Healthy settings");
        var localSection = Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Local settings");
        var field = Assert.IsType<AgentEditorSelectFieldViewModel>(Assert.Single(localSection.Fields));

        await host.ViewModel.ExecuteEditorActionAsync(Assert.Single(field.IconActions));

        var error = Assert.Single(host.ViewModel.EditorSections, static section => section.IsError);
        Assert.Contains("runtime.editor.refresh", error.DiagnosticText, StringComparison.Ordinal);
        Assert.Same(healthySection, Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Healthy settings"));

        error.RetryCommand!.Execute(null);
        await host.ViewModel.CurrentEditorSectionRetry.WaitAsync(TimeSpan.FromSeconds(2));

        var refreshed = Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Local settings");
        var refreshedField = Assert.IsType<AgentEditorSelectFieldViewModel>(Assert.Single(refreshed.Fields));
        Assert.Equal("second", Assert.Single(refreshedField.Options).Value);
        Assert.Same(healthySection, Assert.Single(host.ViewModel.EditorSections, section => section.Title == "Healthy settings"));
    }

    [Fact]
    public async Task ContributorRetirementCancellation_RemovesRetiredSectionWithoutAffectingHealthyContributor()
    {
        var retiring = new BlockingRetirementWorkspaceEditorContributor("local");
        var healthy = new ScriptedWorkspaceEditorContributor("local", "healthy-settings", "Healthy settings");
        using var host = await EditorTestHost.CreateWithPausedCatalogAsync(
            waitForEditor: false,
            (retiring, "local.package"),
            (healthy, "healthy.package"));

        // Retire after the observer has its cursor, but hold event delivery
        // until the in-flight discovery has handled the retirement.
        await Task.WhenAll(host.EditorCatalogWatching, retiring.Started.Task).WaitAsync(TimeSpan.FromSeconds(2));
        var initialRefresh = host.ViewModel.CurrentEditorSectionRefresh;
        var retirement = host.Catalog.RetireProviderAsync(retiring);
        await Task.WhenAll(initialRefresh, retirement).WaitAsync(TimeSpan.FromSeconds(2));
        var healthySection = Assert.Single(host.ViewModel.EditorSections, section => !section.IsError);
        Assert.Equal("Healthy settings", healthySection.Title);

        host.ResumeCatalogNotifications();
        await WaitUntilAsync(() => !ReferenceEquals(initialRefresh, host.ViewModel.CurrentEditorSectionRefresh));
        await host.ViewModel.CurrentEditorSectionRefresh.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(healthySection, Assert.Single(host.ViewModel.EditorSections));
    }

    [Fact]
    public async Task UnknownContributorException_IsContainedAsUnavailableWithoutAffectingHealthyContributor()
    {
        var failing = new ScriptedWorkspaceEditorContributor("local", "local-settings", "Local settings");
        var invariant = new InvalidOperationException("local contributor invariant");
        failing.EnqueueDiscovery(_ => ValueTask.FromException<IReadOnlyList<AgentEditorSection>>(invariant));
        var healthy = new ScriptedWorkspaceEditorContributor("local", "healthy-settings", "Healthy settings");
        // The fault retires its provider immediately. Observe the error before
        // the catalog notification removes the retired section from the UI.
        using var host = await EditorTestHost.CreateWithPausedCatalogAsync(
            waitForEditor: true,
            (failing, "local.package"),
            (healthy, "healthy.package"));

        var healthySection = Assert.Single(host.ViewModel.EditorSections, static section => !section.IsError);
        Assert.Equal("Healthy settings", healthySection.Title);
        Assert.Contains("package-invariant-failure", Assert.Single(host.ViewModel.EditorSections, static section => section.IsError).DiagnosticText);
        Assert.Equal("local.package", host.Catalog.LastInvariantViolationPackageId);
        Assert.Equal(1, host.Catalog.InvariantViolationReportCount);
        Assert.Equal("healthy.package", Assert.Single((await host.Catalog.WorkspaceEditors.ListAsync()).Providers).PackageId);

        host.ResumeCatalogNotifications();
        await WaitUntilAsync(() => TrySnapshot(host.ViewModel.EditorSections, out var sections)
            && sections is [{ IsError: false, Title: "Healthy settings" }]);
        await host.ViewModel.CurrentEditorSectionRefresh.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(healthySection, Assert.Single(host.ViewModel.EditorSections));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("lazy")]
    [InlineData("concurrent-mutation")]
    [InlineData("over-budget")]
    public async Task MalformedContributorGraph_IsolatesOnlyExactOwnerAndKeepsHealthySection(string failureKind)
    {
        var malformed = new ScriptedWorkspaceEditorContributor("local", "malformed-settings", "Malformed settings");
        malformed.EnqueueDiscovery(_ => ValueTask.FromResult(CreateMalformedGraph(failureKind)));
        var healthy = new ScriptedWorkspaceEditorContributor("local", "healthy-settings", "Healthy settings");

        // Observe the failed discovery before its fault event starts a second UI
        // refresh. Retirement and exact-endpoint isolation still happen immediately.
        using var host = await EditorTestHost.CreateWithPausedCatalogAsync(
            waitForEditor: true,
            (malformed, "malformed.package"),
            (healthy, "healthy.package"));

        Assert.Equal("Healthy settings", Assert.Single(
            host.ViewModel.EditorSections,
            static section => !section.IsError).Title);
        Assert.Contains(
            "package-invariant-failure",
            Assert.Single(host.ViewModel.EditorSections, static section => section.IsError).DiagnosticText,
            StringComparison.Ordinal);
        Assert.Equal("malformed.package", host.Catalog.LastInvariantViolationPackageId);
        Assert.Equal(1, host.Catalog.InvariantViolationReportCount);
        Assert.Equal(
            "healthy.package",
            Assert.Single((await host.Catalog.WorkspaceEditors.ListAsync()).Providers).PackageId);
        host.ResumeCatalogNotifications();
        await WaitUntilAsync(() => TrySnapshot(host.ViewModel.EditorSections, out var sections)
            && sections is [{ IsError: false, Title: "Healthy settings" }]);
    }

    [Fact]
    public void GraphSnapshot_DeepClonesAllNestedCollections()
    {
        var parameters = new Dictionary<string, string?> { ["tab"] = "runtime" };
        var options = new List<AgentEditorOption> { new("one", "One", "First") };
        var items = new List<AgentEditorListItem>
        {
            new("item", "/workspace", IsDefault: true) { SecondaryValue = "/cache" },
        };
        var actions = new List<AgentEditorAction>
        {
            new("settings", "Settings", AgentEditorActionKind.OpenPackageSettings, "target.package", parameters),
        };
        var fields = new List<AgentEditorField>
        {
            new("field", "Field", AgentEditorFieldKind.PathList, Options: options, Items: items)
            {
                Actions = actions,
            },
        };
        var sections = new List<AgentEditorSection>
        {
            new("section", "Section", "Description", fields),
        };

        var snapshot = AgentEditorGraphSnapshot.Capture(sections);
        parameters.Clear();
        options.Clear();
        items.Clear();
        actions.Clear();
        fields.Clear();
        sections.Clear();

        var field = Assert.Single(Assert.Single(snapshot).Fields);
        Assert.Equal("one", Assert.Single(field.Options!).Value);
        Assert.Equal("/workspace", Assert.Single(field.Items!).Value);
        Assert.Equal("runtime", Assert.Single(Assert.Single(field.Actions!).Parameters!).Value);
    }

    [Fact]
    public async Task Discovery_MaterializesGraphThroughExactRpcReference()
    {
        using var catalog = new RegressionTestExtensionCatalog();
        var contributor = new ScriptedWorkspaceEditorContributor("local", "leased", "Leased");
        catalog.AddProvider(RegressionTestAppBindings.WorkspaceEditors, contributor, "leased.package");
        var provider = await catalog.GetRequiredProviderAsync(catalog.WorkspaceEditors);
        var now = DateTimeOffset.UtcNow;
        var context = new AgentWorkspaceEditorContext(
            new AgentApp::Sunder.Package.Agent.Contracts.Models.AgentWorkspaceRecord("workspace", "Workspace", null, now, now),
            "local",
            "binding");

        var result = await AgentWorkspaceEditorInvocation.ReadSectionsAsync(
            provider,
            context,
            AgentEditorInvocationOperation.Discovery,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("leased", Assert.Single(result.Result).SectionId);
        var retained = new AgentEditorSectionViewModel(provider, context, Assert.Single(result.Result));
        Assert.True(retained.CanRetain(provider, context, Assert.Single(result.Result)));
        await catalog.RetireProviderAsync(contributor);
        var replacement = new ScriptedWorkspaceEditorContributor("local", "leased", "Leased");
        catalog.AddProvider(RegressionTestAppBindings.WorkspaceEditors, replacement, "leased.package");
        var replacementProvider = await catalog.GetRequiredProviderAsync(catalog.WorkspaceEditors);
        Assert.False(retained.CanRetain(replacementProvider, context, Assert.Single(result.Result)));
    }

    public static TheoryData<string> RetrySupersessionKinds => new()
    {
        "workspace",
        "target",
        "adaptive",
    };

    [Theory]
    [MemberData(nameof(RetrySupersessionKinds))]
    public async Task RetryCompletion_CannotApplyAfterEditorIntentIsSuperseded(string supersessionKind)
    {
        var contributor = new ScriptedWorkspaceEditorContributor("local", "local-settings", "Local settings");
        contributor.EnqueueDiscovery(_ => ValueTask.FromException<IReadOnlyList<AgentEditorSection>>(
            RuntimeFailure("runtime.editor.discovery", "stale-retry")));
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        contributor.EnqueueDiscovery(async _ =>
        {
            retryStarted.TrySetResult();
            await releaseRetry.Task;
            return [new AgentEditorSection("local-settings", "Recovered settings", null, [])];
        });
        using var host = await EditorTestHost.CreateWithSecondWorkspaceAsync(
            (contributor, "local.package"));
        var error = Assert.Single(host.ViewModel.EditorSections, static section => section.IsError);

        error.RetryCommand!.Execute(null);
        await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        switch (supersessionKind)
        {
            case "workspace":
                host.ViewModel.ActivateWorkspace(host.ViewModel.Workspaces.Single(workspace =>
                    workspace.WorkspaceId == host.SecondWorkspace!.WorkspaceId));
                break;
            case "target":
                host.ViewModel.SelectedExecutionTarget = ExecutionTargetOption.Unconfigured;
                host.ViewModel.SelectedExecutionTarget = host.ViewModel.ExecutionTargets.Single(target =>
                    string.Equals(target.TargetId, "local", StringComparison.OrdinalIgnoreCase));
                break;
            case "adaptive":
                host.ViewModel.IsCompactLayout = true;
                host.ViewModel.IsCompactLayout = false;
                break;
            default:
                throw new InvalidOperationException($"Unknown supersession kind '{supersessionKind}'.");
        }

        releaseRetry.TrySetResult();
        await host.ViewModel.CurrentEditorSectionRetry.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.DoesNotContain(host.ViewModel.EditorSections, section => section.Title == "Recovered settings");
    }

    private static SunderRpcException RuntimeFailure(string code, string correlationId)
        => new(new SunderRpcError(
            SunderRpcErrorKind.Domain,
            code,
            $"Workspace editor RPC failed ({correlationId})."));

    private static IReadOnlyList<AgentEditorSection> CreateMalformedGraph(string failureKind)
        => failureKind switch
        {
            "null" => null!,
            "lazy" =>
            [
                new AgentEditorSection(
                    "lazy",
                    "Lazy",
                    null,
                    new ThrowingReadOnlyList<AgentEditorField>(new InvalidOperationException("lazy field failure"))),
            ],
            "concurrent-mutation" => new MutatingReadOnlyList<AgentEditorSection>(
                [new AgentEditorSection("mutable", "Mutable", null, [])]),
            "over-budget" => Enumerable.Range(0, 33)
                .Select(index => new AgentEditorSection($"section-{index}", $"Section {index}", null, []))
                .ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind), failureKind, null),
        };

    private static AgentEditorSection CreateRefreshSection(
        string sectionId,
        string title,
        string option)
        => new(
            sectionId,
            title,
            null,
            [
                new AgentEditorField(
                    "image",
                    "Image",
                    AgentEditorFieldKind.Select,
                    Options: [new AgentEditorOption(option, option)])
                {
                    Actions =
                    [
                        new AgentEditorAction(
                            "refresh-image",
                            "Refresh images",
                            AgentEditorActionKind.RefreshField),
                    ],
                },
            ]);

    private sealed class EditorTestHost : IDisposable
    {
        private readonly RegressionTestPackageScope _scope;
        private readonly PausedServiceProviderEvents<AppServices.IWorkspaceEditorService> _catalogEvents;

        private EditorTestHost(
            RegressionTestPackageScope scope,
            RegressionTestExtensionCatalog catalog,
            AgentWorkspacesViewModel viewModel,
            AgentWorkspaceRecord? secondWorkspace,
            PausedServiceProviderEvents<AppServices.IWorkspaceEditorService> catalogEvents)
        {
            _scope = scope;
            Catalog = catalog;
            ViewModel = viewModel;
            SecondWorkspace = secondWorkspace;
            _catalogEvents = catalogEvents;
        }

        public Task EditorCatalogWatching => _catalogEvents.Watching;
        public void ResumeCatalogNotifications() => _catalogEvents.Resume();

        public RegressionTestExtensionCatalog Catalog { get; }

        public AgentWorkspacesViewModel ViewModel { get; }

        public AgentWorkspaceRecord? SecondWorkspace { get; }

        public static Task<EditorTestHost> CreateAsync(
            params (IAgentWorkspaceEditorContributor Contributor, string PackageId)[] contributors)
            => CreateAsync(waitForEditor: true, createSecondWorkspace: false, pauseCatalogNotifications: false, contributors);

        public static Task<EditorTestHost> CreateWithPausedCatalogAsync(
            bool waitForEditor,
            params (IAgentWorkspaceEditorContributor Contributor, string PackageId)[] contributors)
            => CreateAsync(waitForEditor, createSecondWorkspace: false, pauseCatalogNotifications: true, contributors);

        public static Task<EditorTestHost> CreateWithSecondWorkspaceAsync(
            params (IAgentWorkspaceEditorContributor Contributor, string PackageId)[] contributors)
            => CreateAsync(waitForEditor: true, createSecondWorkspace: true, pauseCatalogNotifications: false, contributors);

        private static async Task<EditorTestHost> CreateAsync(
            bool waitForEditor,
            bool createSecondWorkspace,
            bool pauseCatalogNotifications,
            params (IAgentWorkspaceEditorContributor Contributor, string PackageId)[] contributors)
        {
            var scope = RegressionTestPackageScope.Create();
            try
            {
                var catalog = new RegressionTestExtensionCatalog();
                catalog.AddProvider(
                    RegressionTestBindings.ExecutionTargets,
                    new TestExecutionTarget("local"),
                    "local.package");
                foreach (var (contributor, packageId) in contributors)
                {
                    catalog.AddProvider(
                        RegressionTestAppBindings.WorkspaceEditors,
                        contributor,
                        packageId);
                }

                var workspaceService = new AgentWorkspaceService(new AgentLocalStore(scope.Context));
                var firstWorkspace = workspaceService.CreateWorkspace("First workspace");
                workspaceService.SavePrimaryExecutionBinding(firstWorkspace.WorkspaceId, "local");
                var secondWorkspace = createSecondWorkspace
                    ? workspaceService.CreateWorkspace("Second workspace")
                    : null;
                var targetService = new AgentExecutionTargetService(catalog.ExecutionTargets);
                var events = new PausedServiceProviderEvents<AppServices.IWorkspaceEditorService>(catalog.WorkspaceEditors);
                if (!pauseCatalogNotifications) events.Resume();
                else
                    foreach (var (contributor, _) in contributors)
                        if (contributor is ScriptedWorkspaceEditorContributor scripted)
                            scripted.DiscoveryBarrier = events.Watching;
                var viewModel = new AgentWorkspacesViewModel(
                    AgentRoleBoundary.As<AgentApp::Sunder.Package.Agent.Runtime.IAgentWorkspaceGateway>(workspaceService),
                    AgentRoleBoundary.As<AgentApp::Sunder.Package.Agent.Runtime.IAgentExecutionGateway>(targetService),
                    events);
                await viewModel.InitializeAsync();
                if (waitForEditor)
                {
                    await viewModel.CurrentEditorSectionRefresh.WaitAsync(TimeSpan.FromSeconds(2));
                }
                return new EditorTestHost(scope, catalog, viewModel, secondWorkspace, events);
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            ResumeCatalogNotifications();
            Catalog.Dispose();
            _scope.Dispose();
        }
    }

    private sealed class ScriptedWorkspaceEditorContributor(
        string targetId,
        string sectionId,
        string title) : IAgentWorkspaceEditorContributor
    {
        private readonly Queue<Func<CancellationToken, ValueTask<IReadOnlyList<AgentEditorSection>>>> _discoveries = [];
        private readonly Queue<Func<CancellationToken, ValueTask<AgentEditorSaveResult>>> _saves = [];

        public string ContributorId => sectionId + "-contributor";

        public ValueTask<AgentAppServiceIdentity> DescribeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<AgentAppServiceIdentity>(new AgentAppServiceIdentity(ContributorId, ContributorId));
        }

        public int DiscoveryCount { get; private set; }

        public int SaveCount { get; private set; }

        public Task? DiscoveryBarrier { get; set; }

        public bool CanEdit(AgentWorkspaceEditorContext context)
            => string.Equals(context.TargetId, targetId, StringComparison.OrdinalIgnoreCase);

        public ValueTask<bool> CanEditAsync(AgentWorkspaceEditorContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(CanEdit(context));
        }

        public void EnqueueDiscovery(
            Func<CancellationToken, ValueTask<IReadOnlyList<AgentEditorSection>>> discovery)
            => _discoveries.Enqueue(discovery);

        public void EnqueueSave(Func<CancellationToken, ValueTask<AgentEditorSaveResult>> save)
            => _saves.Enqueue(save);

        public async ValueTask<IReadOnlyList<AgentEditorSection>> GetSectionsAsync(
            AgentWorkspaceEditorContext context,
            CancellationToken cancellationToken = default)
        {
            if (DiscoveryBarrier is not null) await DiscoveryBarrier.WaitAsync(cancellationToken);
            DiscoveryCount++;
            return _discoveries.Count > 0
                ? await _discoveries.Dequeue()(cancellationToken)
                : [new AgentEditorSection(sectionId, title, null, [])];
        }

        public ValueTask<AgentEditorSaveResult> SaveSectionAsync(
            AgentWorkspaceEditorContext context,
            AgentEditorSaveRequest request,
            CancellationToken cancellationToken = default)
        {
            SaveCount++;
            return _saves.Count > 0
                ? _saves.Dequeue()(cancellationToken)
                : ValueTask.FromResult(AgentEditorSaveResult.Ok("Saved."));
        }
    }

    private sealed class BlockingRetirementWorkspaceEditorContributor(string targetId)
        : IAgentWorkspaceEditorContributor
    {
        public string ContributorId => "retiring-contributor";

        public ValueTask<AgentAppServiceIdentity> DescribeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<AgentAppServiceIdentity>(new AgentAppServiceIdentity(ContributorId, ContributorId));
        }

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanEdit(AgentWorkspaceEditorContext context)
            => string.Equals(context.TargetId, targetId, StringComparison.OrdinalIgnoreCase);

        public ValueTask<bool> CanEditAsync(AgentWorkspaceEditorContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(CanEdit(context));
        }

        public async ValueTask<IReadOnlyList<AgentEditorSection>> GetSectionsAsync(
            AgentWorkspaceEditorContext context,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return [];
        }

        public ValueTask<AgentEditorSaveResult> SaveSectionAsync(
            AgentWorkspaceEditorContext context,
            AgentEditorSaveRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(AgentEditorSaveResult.Ok("Saved."));
    }

    private sealed class ThrowingReadOnlyList<T>(Exception exception) : IReadOnlyList<T>
    {
        public int Count => 1;

        public T this[int index] => throw exception;

        public IEnumerator<T> GetEnumerator() => throw exception;

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class MutatingReadOnlyList<T>(IEnumerable<T> values) : IReadOnlyList<T>
    {
        private readonly List<T> _values = [.. values];

        public int Count => _values.Count;

        public T this[int index]
        {
            get
            {
                _values.Clear();
                return _values[index];
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            foreach (var value in _values)
            {
                _values.Clear();
                yield return value;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class TestExecutionTarget(string targetId) : IAgentExecutionTarget
    {
        public AgentExecutionTargetDescriptor Descriptor { get; } =
            new(targetId, targetId, "Test target", null, SupportsShell: false, SupportsFiles: false);

        public ValueTask<AgentExecutionTargetReadiness> GetReadinessAsync(
            AgentExecutionTargetContext context,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AgentExecutionTargetReadiness(
                targetId,
                targetId,
                AgentExecutionTargetReadinessStatus.Ready,
                "Ready."));

        public ValueTask<AgentExecutionShellDescriptor> GetShellAsync(
            AgentExecutionTargetContext context,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AgentResolvedResource> ResolveFileResourceAsync(
            AgentExecutionTargetContext context,
            string path,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AgentShellCommandResult> ExecuteShellAsync(
            AgentExecutionTargetContext context,
            AgentShellCommandRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AgentFileReadResult> ReadFileAsync(
            AgentExecutionTargetContext context,
            AgentFileReadRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AgentFileMutationResult> WriteFileAsync(
            AgentExecutionTargetContext context,
            AgentFileWriteRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AgentFileMutationResult> DeleteFileAsync(
            AgentExecutionTargetContext context,
            AgentFileDeleteRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static bool TrySnapshot<T>(IEnumerable<T> source, out T[] snapshot)
    {
        try
        {
            snapshot = source.ToArray();
            return true;
        }
        catch (InvalidOperationException)
        {
            snapshot = [];
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
