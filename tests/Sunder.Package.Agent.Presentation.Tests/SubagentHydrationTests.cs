extern alias SubagentsApp;
extern alias AgentApp;

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.Package.Agent.Services;
using AppSubagents = SubagentsApp::Sunder.Package.Agent.Subagents.Runtime;
using System.Collections.Specialized;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Tests;
using Xunit;
using PresentationDispatcher = SubagentsApp::Sunder.Package.Agent.Shared.Presentation.PresentationDispatcher;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed class SubagentHydrationTests
{
    [AvaloniaFact]
    public async Task WorkspaceSubagentsShareTheEditorAndFollowSelectionWithoutLosingGlobalDrafts()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var extensions = new RegressionTestExtensionCatalog();
        await using var runtime = RegressionTestRuntime.Create(scope.Context, extensions);
        var workspaces = runtime.GetRequiredService<AgentWorkspaceService>();
        var project = workspaces.CreateWorkspace("Game");
        var other = workspaces.CreateWorkspace("Other");
        var root = Path.Combine(scope.RootPath, "checkout");
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var folder = Directory.CreateDirectory(Path.Combine(root, ".sunder", "subagents")).FullName;
        workspaces.SaveWorkspaceAggregate(project.WorkspaceId, "Game", null,
            [new("checkout", project.WorkspaceId, root, true, 0, default, default)], [], null);
        var owner = extensions.AddOwnerRuntimeProvider(runtime.GetRequiredService<Sunder.Package.Agent.Runtime.AgentOwnerRuntimeProvider>());
        var selection = new AgentApp::Sunder.Package.Agent.Services.AgentChatSelectionStateService(owner);
        await selection.SaveSelectedWorkspaceIdAsync(project.WorkspaceId);
        // A second runtime cannot supply the folder or intercept selection changes.
        using var otherScope = RegressionTestPackageScope.Create();
        var otherServices = RenderedViewComposition.CreateAgentServices(otherScope);
        using var otherProfiles = otherServices.ProfileService;
        await using var otherExtensions = otherServices.ExtensionCatalog;
        extensions.AddProvider(RegressionTestBindings.RuntimeCatalog, new AgentRuntimeCatalog(
            otherServices.SessionService, otherProfiles, otherServices.WorkspaceService), "example.other");
        extensions.AddRuntimeCatalog(runtime.GetRequiredService<AgentRuntimeCatalog>());
        var service = new SubagentService(new SubagentStore(scope.Context));
        var global = service.CreateSubagent("Reviewer");
        service.SaveSubagent(global.SubagentId, global.DisplayName, "Review code for correctness and maintainability.",
            "Focus on changes in the current branch.", null, null, []);
        var researcher = service.CreateSubagent("Researcher");
        service.SaveSubagent(researcher.SubagentId, researcher.DisplayName, "Find technical references.", null, null, null, []);
        var path = Path.Combine(folder, "reviewer.json");
        const string original = """
            {
              "displayName":"Reviewer",
              "description":"Review gameplay changes and identify regressions.",
              "instructions":"Check combat balance, unit movement and save compatibility. Report risks with file and line references.",
              "capabilities":[{"kind":"tool","capabilityId":"read","sourceId":"files"}]
            }
            """;
        await File.WriteAllTextAsync(path, original);
        await using var gateway = new WorkerBackedSubagentManagementGateway(service, extensions);
        using var model = new SubagentsViewModel(gateway) { IsCompactLayout = true };
        using var view = new SubagentsView(model);
        var window = new Window { Width = 486, Height = 686, Content = view };
        window.Show();
        try
        {
            await model.InitializeAsync();
            Assert.True(model.CanCreateHere, model.StatusText);
            Assert.Equal(2, model.GlobalSubagents.Count);
            var initial = Assert.Single(model.WorkspaceSubagents);
            Assert.Equal("Review gameplay changes and identify regressions.", initial.DescriptionDisplay);
            Assert.Equal(2, (await gateway.ListSubagentsAsync()).Count);
            var localList = view.FindControl<ListBox>("WorkspaceSubagentList")!;
            var globalList = view.FindControl<ListBox>("GlobalSubagentList")!;
            await Layout();
            Assert.True(localList.IsEffectivelyVisible && globalList.IsEffectivelyVisible);
            var refresh = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => b.Command == model.RefreshSubagentsCommand);
            Assert.True(refresh.IsEffectivelyVisible && refresh.IsEffectivelyEnabled);
            UiCapture.Save(window, "workspace-subagents");
            var title = Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Subagents");
            var titleWidth = title.Bounds.Width;
            window.Width = 320;
            await Layout();
            Assert.True(titleWidth > 0 && title.Bounds.Width >= titleWidth - 1);
            Assert.InRange(view.FindControl<Border>("SubagentListPane")!.Bounds.Width, 319, 320);
            UiCapture.Save(window, "subagent-narrow");
            await RenderedWorkspaceFixture.CheckCreationMenuAsync(window, "subagent", refresh,
                model.CreateWorkspaceSubagentCommand, model.CreateSubagentCommand, canCreateHere: true);
            window.Width = 486;
            await Layout();
            model.ToggleWorkspaceCommand.Execute(null);
            Assert.False(localList.IsVisible);
            model.ToggleWorkspaceCommand.Execute(null);
            model.ToggleGlobalCommand.Execute(null);
            Assert.False(globalList.IsVisible);
            model.ToggleGlobalCommand.Execute(null);
            model.ActivateSubagent(initial);
            await Ready();
            Assert.False(model.IsDirty);
            Assert.Contains("combat balance", model.Instructions);
            Assert.False(model.SaveSubagentCommand.CanExecute(null));
            UiCapture.Save(window, "subagent-checkout");
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            model.DisplayName = "Gameplay reviewer";
            await model.SaveSubagentCommand.ExecuteAsync(null);
            Assert.False(model.IsStatusError, model.StatusText);
            var updated = await File.ReadAllTextAsync(path);
            Assert.Contains("Gameplay reviewer", updated);
            Assert.Contains("\"read\"", updated);
            Assert.Equal("Reviewer", service.GetSubagent(global.SubagentId)!.DisplayName);
            await model.RefreshWorkspaceAsync(default);
            model.ActivateSubagent(Assert.Single(model.WorkspaceSubagents));
            await Ready();
            window.Width = 1100;
            window.Height = 820;
            await Layout();
            await Ready();
            Assert.True(model.ShowWideLayout);
            Assert.True(title.Bounds.Width >= titleWidth - 1);
            UiCapture.Save(window, "subagent-wide");
            model.Instructions = "Keep this draft";
            var external = Path.Combine(folder, "external.json");
            await File.WriteAllTextAsync(external, """{"displayName":"External","description":"Run tests"}""");
            await model.RefreshSubagentsCommand.ExecuteAsync(null);
            await Ready();
            Assert.Contains(model.WorkspaceSubagents, p => p.DisplayName == "External");
            Assert.True(model.IsDirty && !model.HasFileConflict);
            File.Delete(external);
            await File.WriteAllTextAsync(path, """
                {"displayName":"Reviewer","description":"Check gameplay changes.",
                 "chatProviderId":"offline","chatModelId":"custom-model","chatModelSettingsJson":"{\"reasoningVariantId\":\"careful\"}",
                 "capabilities":[{"kind":"tool","capabilityId":"project-tool"}]}
                """);
            await model.RefreshSubagentsCommand.ExecuteAsync(null);
            await Ready();
            Assert.Equal(initial.SubagentId, Assert.Single(model.WorkspaceSubagents).SubagentId);
            Assert.Equal("Keep this draft", model.Instructions);
            Assert.True(model.HasFileConflict);
            Assert.False(model.SaveSubagentCommand.CanExecute(null) || model.DeleteSubagentCommand.CanExecute(null));
            model.DiscardConflictingDraftCommand.Execute(null);
            await Ready();
            Assert.False(model.HasFileConflict || model.IsDirty);
            Assert.Equal("Check gameplay changes.", model.Description);
            await File.WriteAllTextAsync(path, File.ReadAllText(path).Replace("Check gameplay changes.", "Check the latest build."));
            await model.RefreshSubagentsCommand.ExecuteAsync(null);
            await Ready();
            Assert.Equal("Check the latest build.", model.Description);
            Assert.False(model.IsDirty || model.HasFileConflict);
            model.Instructions = "Report any regressions.";
            await model.SaveSubagentCommand.ExecuteAsync(null);
            await Ready();
            Assert.False(model.IsStatusError, model.StatusText);
            updated = await File.ReadAllTextAsync(path);
            Assert.Contains("Report any regressions.", updated);
            Assert.Contains("offline", updated);
            Assert.Contains("custom-model", updated);
            Assert.Contains("careful", updated);
            Assert.Contains("project-tool", updated);
            model.SelectedGlobal = model.GlobalSubagents.Single(a => a.SubagentId == global.SubagentId);
            await Ready();
            model.Instructions = "Private draft";
            await selection.SaveSelectedWorkspaceIdAsync(other.WorkspaceId);
            await RenderedViewWaits.WaitUntilAsync(() => !model.HasWorkspaceSubagents && !model.IsBusy, () => model.StatusText);
            Assert.False(model.CanCreateHere);
            Assert.True(model.ShowGlobalSubagents);
            Assert.Equal("Private draft", model.Instructions);
            var stale = await Assert.ThrowsAsync<Sunder.Sdk.Rpc.SunderRpcException>(() => gateway.ChangeWorkspaceAsync(
                new(AppSubagents.WorkspaceSubagentOperation.Delete, initial.SubagentId, initial.WorkspaceDigest), default));
            Assert.Equal("subagents.owner.operation-failed", stale.Error.Code);
            Assert.Equal(updated, await File.ReadAllTextAsync(path));
            await selection.SaveSelectedWorkspaceIdAsync(project.WorkspaceId);
            await model.RefreshWorkspaceAsync(default);
            await Ready();
            await RenderedWorkspaceFixture.CheckCreationMenuAsync(window, "subagent", refresh,
                model.CreateWorkspaceSubagentCommand, model.CreateSubagentCommand, canCreateHere: true, createHere: true);
            await model.CreateWorkspaceSubagentCommand.ExecutionTask!;
            await Ready();
            Assert.True(model.IsWorkspaceSubagent, model.StatusText);
            Assert.Equal(2, Directory.GetFiles(folder).Length);
            await model.DeleteSubagentCommand.ExecuteAsync(null);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(folder)));
            Assert.Equal(2, service.ListSubagents().Count);
        }
        finally { window.Close(); }

        async Task Layout() => await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
        async Task Ready()
        {
            await RenderedViewWaits.WaitUntilAsync(() => model.IsEditorEnabled && !model.IsBusy, () => model.StatusText);
            await Layout();
        }
    }

    [AvaloniaFact]
    public async Task SubagentsViewModel_SaveAndDelete_CompactLayout_ReturnToListAndClearSelection()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var extensions = new RegressionTestExtensionCatalog();
        var provider = new DelayedChatProvider();
        provider.Models.SetResult([new AgentModelDescriptor("model", "Model", 16_000, 2_000)]);
        extensions.AddProvider(RegressionTestBindings.ChatProviders, provider);
        var service = new SubagentService(new SubagentStore(scope.Context));
        var subagent = service.CreateSubagent("Alpha Subagent");
        await using var gateway = new WorkerBackedSubagentManagementGateway(service, extensions);
        using var viewModel = new SubagentsViewModel(gateway) { IsCompactLayout = true };
        await viewModel.InitializeAsync();
        await OpenReadyEditorAsync();
        viewModel.Description = "Handles focused tasks.";
        Assert.True(viewModel.SaveSubagentCommand.CanExecute(null));
        await viewModel.SaveSubagentCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsEditorActive);
        Assert.Null(viewModel.SelectedSubagent);
        Assert.Empty(viewModel.StatusText);
        Assert.False(viewModel.HasStatusText);
        Assert.Equal("Handles focused tasks.", service.GetSubagent(subagent.SubagentId)?.Description);

        await OpenReadyEditorAsync();
        Assert.True(viewModel.DeleteSubagentCommand.CanExecute(null));
        await viewModel.DeleteSubagentCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsEditorActive);
        Assert.Null(viewModel.SelectedSubagent);
        Assert.Empty(viewModel.Subagents);
        Assert.Null(service.GetSubagent(subagent.SubagentId));

        async Task OpenReadyEditorAsync()
        {
            viewModel.ActivateSubagent(viewModel.Subagents.Single(item => item.SubagentId == subagent.SubagentId));
            Assert.Equal(subagent.SubagentId, viewModel.SelectedSubagent?.SubagentId);
            Assert.True(viewModel.ShowCompactEditor);
            // Row activation navigates immediately; the bound editor cannot accept input until hydration finishes.
            await RenderedViewWaits.WaitUntilAsync(() => viewModel.IsEditorEnabled && !viewModel.IsBusy,
                () => $"Hydrating: {viewModel.IsHydrating}; status: {viewModel.StatusText}");
            Assert.False(viewModel.IsStatusError, viewModel.StatusText);
        }
    }

    [AvaloniaFact]
    public async Task SubagentsViewModel_Save_WideLayout_KeepsEditorLoadedAndAutoClearsSuccess()
    {
        using var scope = RegressionTestPackageScope.Create();
        await using var extensions = new RegressionTestExtensionCatalog();
        var provider = new DelayedChatProvider();
        provider.Models.SetResult([new AgentModelDescriptor("model", "Model", 16_000, 2_000)]);
        extensions.AddProvider(RegressionTestBindings.ChatProviders, provider);
        var service = new SubagentService(new SubagentStore(scope.Context));
        var subagent = service.CreateSubagent("Alpha Subagent");
        await using var gateway = new WorkerBackedSubagentManagementGateway(service, extensions);
        var clock = new ManualTimeProvider();
        using var viewModel = new SubagentsViewModel(gateway, null, PresentationDispatcher.Capture(), clock);
        await viewModel.InitializeAsync();
        Assert.Equal(subagent.SubagentId, viewModel.SelectedSubagent?.SubagentId);
        viewModel.Subagents.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset)
                viewModel.SelectedSubagent = null;
        };
        viewModel.Description = "Handles focused tasks.";

        await viewModel.SaveSubagentCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsEditorActive);
        Assert.Equal(subagent.SubagentId, viewModel.SelectedSubagent?.SubagentId);
        Assert.Equal("Handles focused tasks.", viewModel.Description);
        Assert.Equal("Handles focused tasks.", service.GetSubagent(subagent.SubagentId)?.Description);
        Assert.Equal("Subagent saved.", viewModel.StatusText);
        Assert.True(viewModel.HasStatusText);
        Assert.True(viewModel.IsStatusSuccess);
        Assert.False(viewModel.IsStatusWarning);
        Assert.False(viewModel.IsStatusError);

        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.HasStatusText) && !viewModel.HasStatusText)
                cleared.TrySetResult();
        };
        clock.Advance(TimeSpan.FromSeconds(3));
        await cleared.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Empty(viewModel.StatusText);
        Assert.Equal(SubagentStatusKind.None, viewModel.StatusKind);
    }

    [AvaloniaFact]
    public async Task HydrationDisablesSaveAndNeverMarksConcurrentEditClean()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        var provider = new DelayedChatProvider();
        extensions.AddProvider(RegressionTestBindings.ChatProviders, provider);
        var service = new SubagentService(new SubagentStore(scope.Context));
        var subagent = service.CreateSubagent("Subagent");
        service.SaveSubagent(
            subagent.SubagentId,
            subagent.DisplayName,
            "Required description",
            subagent.Instructions,
            provider.Descriptor.ProviderId,
            "model",
            []);
        using var gateway = new WorkerBackedSubagentManagementGateway(service, extensions);
        using var viewModel = new SubagentsViewModel(gateway);

        var initialization = viewModel.InitializeAsync();
        var concurrentInitialization = viewModel.InitializeAsync();
        await provider.LoadStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        var adapter = Adapt(viewModel);
        AdaptiveEditorLifecycleContract.SharedInitialization(adapter, provider.LoadCount);
        AdaptiveEditorLifecycleContract.HydrationBlocksMutation(adapter);
        Assert.True(viewModel.IsHydrating);
        Assert.False(viewModel.IsEditorEnabled);
        Assert.False(viewModel.CanNavigateSubagents);
        Assert.False(viewModel.SaveSubagentCommand.CanExecute(null));

        viewModel.DisplayName = "Edited during hydration";
        provider.Models.SetResult([new AgentModelDescriptor("model", "Model", 16_000, 2_000)]);
        await Task.WhenAll(initialization, concurrentInitialization);

        AdaptiveEditorLifecycleContract.NewerEditRemainsDirty(
            adapter,
            "Edited during hydration",
            "hydration completion");
        Assert.False(viewModel.IsHydrating);
        Assert.Equal("Edited during hydration", viewModel.DisplayName);
        Assert.True(viewModel.IsDirty);
    }

    [AvaloniaFact]
    public async Task BackRetiresNonCooperativeHydrationWithoutWaitingForProvider()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        var provider = new DelayedChatProvider();
        extensions.AddProvider(RegressionTestBindings.ChatProviders, provider);
        var service = new SubagentService(new SubagentStore(scope.Context));
        var subagent = service.CreateSubagent("Subagent");
        service.SaveSubagent(
            subagent.SubagentId,
            subagent.DisplayName,
            "Required description",
            subagent.Instructions,
            provider.Descriptor.ProviderId,
            "model",
            []);
        using var gateway = new WorkerBackedSubagentManagementGateway(service, extensions);
        using var viewModel = new SubagentsViewModel(gateway);

        var initialization = viewModel.InitializeAsync();
        await provider.LoadStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        var lateChanges = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var retired = false;
        viewModel.PropertyChanged += (_, change) =>
        {
            if (Volatile.Read(ref retired)) lateChanges.Enqueue($"{change.PropertyName ?? "*"}: {Environment.StackTrace}");
        };
        try
        {
            await AdaptiveEditorLifecycleContract.RetiredWorkCannotPublishAsync(
                Adapt(viewModel),
                () => { viewModel.BackToSubagentListCommand.Execute(null); Volatile.Write(ref retired, true); },
                () => provider.Models.TrySetResult([new AgentModelDescriptor("model", "Model", 16_000, 2_000)]),
                initialization.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        catch (AdaptiveEditorContractException error)
        {
            throw new InvalidOperationException($"{error.Message} Properties: {string.Join(", ", lateChanges)}. Status: {viewModel.StatusText}", error);
        }
        Assert.Null(viewModel.SelectedSubagent);
        Assert.False(viewModel.IsHydrating);
        Assert.False(viewModel.IsBusy);
    }

    private static IAdaptiveEditorLifecycleAdapter Adapt(SubagentsViewModel viewModel)
        => new DelegateAdaptiveEditorLifecycleAdapter(
            "Subagents",
            () => new AdaptiveEditorSnapshot(
                viewModel.IsHydrating,
                viewModel.SaveSubagentCommand.CanExecute(null),
                viewModel.IsBusy,
                viewModel.IsDirty,
                viewModel.SelectedSubagent?.SubagentId,
                viewModel.DisplayName,
                PublicationCount: 0,
                viewModel.IsRuntimeAvailable
                    ? AdaptiveEditorRuntimeState.Available
                    : AdaptiveEditorRuntimeState.Unavailable),
            viewModel);

    private sealed class DelayedChatProvider : IAgentChatProvider
    {
        private int _loadCount;

        public AgentProviderDescriptor Descriptor { get; } = new(
            "delayed-provider",
            "Delayed Provider",
            [],
            SupportsStreaming: true,
            SupportsInterruptibleRuns: true);

        public TaskCompletionSource LoadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<AgentModelDescriptor>> Models { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int LoadCount => Volatile.Read(ref _loadCount);

        public ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _loadCount);
            LoadStarted.TrySetResult();
            return new ValueTask<IReadOnlyList<AgentModelDescriptor>>(Models.Task);
        }

        public ValueTask<AgentProviderReadiness> GetReadinessAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AgentProviderReadiness(
                Descriptor.ProviderId,
                AgentProviderReadinessStatus.Ready,
                "Ready."));

        public ValueTask<AgentProviderRunCapabilities> GetRunCapabilitiesAsync(
            string? modelId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IChatClient> CreateChatClientAsync(
            AgentChatClientContext context,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
