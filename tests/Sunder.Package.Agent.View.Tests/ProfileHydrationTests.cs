extern alias AgentApp;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using AgentApp::Sunder.Package.Agent.PackageViews;
using AppPresentation = AgentApp::Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Protocol;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Storage;
using Sunder.Package.Agent.Tests;
using Xunit;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed class ProfileHydrationTests
{
    [AvaloniaFact]
    public async Task WorkspaceGroupsCollapseAndFollowTheSelectedWorkspaceWithoutLosingDrafts()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        var provider = new DelayedChatProvider();
        provider.Models.SetResult([new("fast", "Fast", 16000, 2000), new("deep", "Deep review", 32000, 4000)]);
        extensions.AddProvider(RegressionTestBindings.ChatProviders, provider);
        var skills = new ReviewSkills();
        extensions.AddProvider(RegressionTestBindings.SelectableCapabilityProviders, skills);
        using var profiles = CreateProfileService(scope, extensions);
        using var store = new AgentLocalStore(scope.Context);
        var selection = new AgentApp::Sunder.Package.Agent.Services.AgentChatSelectionStateService(scope.Context);
        var workspace = Assert.Single(store.ListWorkspaces());
        var other = new AgentWorkspaceService(store).CreateWorkspace("Other");
        var root = Path.Combine(scope.RootPath, "project");
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        var folder = Directory.CreateDirectory(Path.Combine(root, ".sunder", "agents")).FullName;
        store.SaveWorkspaceAggregate(workspace, [new("project", workspace.WorkspaceId, root, true, 0, default, default)], [], null);
        await selection.SaveSelectedWorkspaceIdAsync(workspace.WorkspaceId);
        var created = await profiles.CreateWorkspaceProfileAsync(workspace.WorkspaceId);
        profiles.SaveProfile(WorkspaceProfileId.ForEdit(created), "Game developer", "Work on gameplay and tools", null, null, null, null, null);
        var path = Path.Combine(folder, "reviewer.json");
        const string original = """
            {
              "displayName":"Reviewer",
              "description":"Review gameplay changes",
              "instructions":"Review changes and report any regressions.",
              "chatProviderId":"delayed-provider",
              "chatModelId":"fast",
              "embeddingProviderId":"uninstalled",
              "embeddingModelId":"search",
              "behaviorLoopId":"review",
              "behaviorLoopSourceId":"team",
              "behaviorLoopSettingsJson":"{\"limit\":2}",
              "capabilities":[{"kind":"tool","capabilityId":"read","sourceId":"files"}]
            }
            """;
        await File.WriteAllTextAsync(path, original);
        await profiles.CreateProfileAsync("Research assistant");
        using var model = RegressionTestAppViews.Profiles(profiles, selection: selection);
        using var view = new AgentProfilesView { DataContext = model };
        var window = new Window { Width = 486, Height = 686, Content = view };
        window.Show();
        try
        {
            await model.InitializeAsync();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Assert.True(model.HasWorkspaceAgents, model.StatusText);
            Assert.Equal(2, model.WorkspaceAgents.Count);
            Assert.Equal(2, model.GlobalAgents.Count);
            var local = view.FindControl<ListBox>("WorkspaceAgentList")!;
            var global = view.FindControl<ListBox>("GlobalAgentList")!;
            Assert.True(local.IsEffectivelyVisible && global.IsEffectivelyVisible);
            var refresh = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => b.Command == model.RefreshAgentsCommand);
            Assert.True(refresh.IsEffectivelyVisible && refresh.IsEffectivelyEnabled);
            UiCapture.Save(window, "workspace-agents");
            window.Width = 320;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Assert.InRange(view.FindControl<Border>("ProfileListPane")!.Bounds.Width, 319, 320);
            UiCapture.Save(window, "agent-narrow");
            await RenderedWorkspaceFixture.CheckCreationMenuAsync(window, "agent", refresh,
                model.CreateWorkspaceProfileCommand, model.CreateProfileCommand, canCreateHere: true);
            window.Width = 486;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            model.ToggleWorkspaceCommand.Execute(null);
            Assert.False(local.IsVisible);
            Assert.True(global.IsVisible);
            model.ToggleWorkspaceCommand.Execute(null);
            model.ToggleGlobalCommand.Execute(null);
            Assert.False(global.IsVisible);
            model.ActivateProfile(model.WorkspaceAgents.Single(p => p.DisplayName == "Reviewer"));
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsBusy);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            var name = view.FindControl<TextBox>("ProfileDisplayNameTextBox")!;
            Assert.True(name.IsEffectivelyVisible && name.IsEffectivelyEnabled);
            Assert.Equal("Review gameplay changes", model.Description);
            Assert.Equal("Review changes and report any regressions.", model.Instructions);
            Assert.Equal("fast", model.SelectedChatModel?.Id);
            Assert.Equal("read", Assert.Single(model.Capabilities.Assignments).CapabilityId);
            Assert.NotNull(skills.LastRequest);
            Assert.Equal(model.SelectedProfile?.ProfileId, skills.LastRequest.Profile?.ProfileId);
            Assert.Equal("review", model.SelectedBehaviorLoop?.LoopId);
            Assert.False(model.IsDirty);
            Assert.Contains(profiles.ListWorkspaceChatProfiles(workspace.WorkspaceId, default), p => p.DisplayName == "Reviewer");
            var save = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => b.Command == model.SaveProfileCommand);
            Assert.Equal("Save", save.Content);
            Assert.True(!save.IsEffectivelyEnabled && save.IsEffectivelyVisible);
            UiCapture.Save(window, "workspace-checkout");
            name.Text = "Code reviewer";
            model.Description = "Review code before merging";
            model.Instructions = "Report regressions first. Include a test for each finding.";
            model.SelectedChatModel = model.ChatModels.Single(m => m.Id == "deep");
            model.PackageCapabilities.Single(o => o.CapabilityId == "tests").IsEnabled = true;
            Assert.True(model.IsDirty);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            Assert.True(model.SaveProfileCommand.CanExecute(null));
            await model.SaveProfileCommand.ExecuteAsync(null);
            await model.CurrentRuntimeRefresh;
            var saved = Assert.Single(profiles.ListWorkspaceChatProfiles(workspace.WorkspaceId, default),
                p => p.DisplayName == "Code reviewer");
            Assert.Equal("deep", saved.ChatModelId);
            Assert.Equal(["read", "tests"], saved.SelectableCapabilityAssignments!.Select(a => a.CapabilityId).Order());
            Assert.Equal("uninstalled", saved.EmbeddingProviderId);
            Assert.Equal("search", saved.EmbeddingModelId);
            Assert.Equal("review", saved.BehaviorLoopId);
            Assert.Equal("team", saved.BehaviorLoopSourceId);
            Assert.Equal("""{"limit":2}""", saved.BehaviorLoopSettingsJson);
            Assert.DoesNotContain(profiles.ListProfiles(), p => p.ProfileId == saved.ProfileId);
            model.ActivateProfile(model.WorkspaceAgents.Single(p => p.ProfileId == saved.ProfileId));
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsBusy);
            Assert.Equal("Review code before merging", model.Description);
            Assert.Equal("Report regressions first. Include a test for each finding.", model.Instructions);
            Assert.Equal("deep", model.SelectedChatModel?.Id);
            Assert.True(model.PackageCapabilities.Single(o => o.CapabilityId == "tests").IsEnabled);
            Assert.Equal(saved.ProfileId, skills.LastRequest?.Profile?.ProfileId);
            Assert.False(model.IsDirty);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            UiCapture.Save(window, "workspace-editor");
            var scroll = name.GetVisualAncestors().OfType<ScrollViewer>().First();
            window.Height = 866;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            scroll.Offset = new Avalonia.Vector(0, scroll.Extent.Height);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            UiCapture.Save(window, "workspace-models");
            scroll.Offset = default;
            window.Height = 686;
            model.Instructions = "Check gameplay changes and run the relevant tests.";
            await model.SaveProfileCommand.ExecuteAsync(null);
            await model.CurrentRuntimeRefresh;
            Assert.Equal("Check gameplay changes and run the relevant tests.", profiles.GetProfile(saved.ProfileId)?.Instructions);
            Assert.Equal("search", profiles.GetProfile(saved.ProfileId)?.EmbeddingModelId);
            Assert.Equal("team", profiles.GetProfile(saved.ProfileId)?.BehaviorLoopSourceId);
            Assert.Equal(2, Directory.GetFiles(folder, "*.json").Length);
            model.ActivateProfile(model.WorkspaceAgents.Single(p => p.ProfileId == created.ProfileId));
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsHydrating);
            model.DisplayName = "Draft name";
            Assert.True(model.IsDirty);
            await selection.SaveSelectedWorkspaceIdAsync(other.WorkspaceId);
            await RenderedViewWaits.WaitUntilAsync(() => !model.HasWorkspaceAgents);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Assert.True(global.IsEffectivelyVisible);
            Assert.False(local.IsEffectivelyVisible);
            Assert.Equal(2, model.Profiles.Count);
            UiCapture.Save(window, "global-agents");
            await RenderedWorkspaceFixture.CheckCreationMenuAsync(window, "agent", refresh,
                model.CreateWorkspaceProfileCommand, model.CreateProfileCommand, canCreateHere: false);
            await selection.SaveSelectedWorkspaceIdAsync(workspace.WorkspaceId);
            await RenderedViewWaits.WaitUntilAsync(() => model.HasWorkspaceAgents);
            model.ActivateProfile(model.WorkspaceAgents.Single(p => p.ProfileId == created.ProfileId));
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsHydrating);
            Assert.Equal("Draft name", model.DisplayName);

            window.Width = 1090;
            window.Height = 800;
            await RenderedViewWaits.WaitUntilAsync(() => model.ShowWideLayout && !model.IsBusy);
            var added = Path.Combine(folder, "external.json");
            await File.WriteAllTextAsync(added, """{"displayName":"External"}""");
            await File.WriteAllTextAsync(path, original);
            await model.RefreshAgentsCommand.ExecuteAsync(null);
            await model.CurrentRuntimeRefresh;
            Assert.Contains(model.WorkspaceAgents, p => p.DisplayName == "External");
            Assert.Equal("Draft name", model.DisplayName);
            Assert.True(model.IsDirty && !model.HasFileConflict);
            model.ActivateProfile(model.WorkspaceAgents.Single(p => p.DisplayName == "Reviewer"));
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsBusy);
            Assert.False(model.IsDirty);
            Assert.Equal(saved.ProfileId, model.SelectedProfile?.ProfileId);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            UiCapture.Save(window, "workspace-wide");

            model.Instructions = "Unsaved changes";
            File.Delete(added);
            var changed = original.Replace("Review changes and report any regressions.", "New instructions from disk.");
            await File.WriteAllTextAsync(path, changed);
            await model.RefreshAgentsCommand.ExecuteAsync(null);
            await model.CurrentRuntimeRefresh;
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsBusy);
            Assert.DoesNotContain(model.WorkspaceAgents, p => p.DisplayName == "External");
            Assert.Equal("Unsaved changes", model.Instructions);
            Assert.True(model.HasFileConflict);
            Assert.False(model.SaveProfileCommand.CanExecute(null) || model.DeleteProfileCommand.CanExecute(null));
            model.DiscardConflictingDraftCommand.Execute(null);
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsBusy && !model.HasFileConflict);
            Assert.Equal("New instructions from disk.", model.Instructions);
            Assert.Equal(changed, await File.ReadAllTextAsync(path));
            await File.WriteAllTextAsync(path, original);
            await model.RefreshAgentsCommand.ExecuteAsync(null);
            await model.CurrentRuntimeRefresh;
            await RenderedViewWaits.WaitUntilAsync(() => !model.IsBusy);
            Assert.Equal("Review changes and report any regressions.", model.Instructions);
            Assert.False(model.IsDirty || model.HasFileConflict);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HydrationDisablesSaveAndNeverMarksConcurrentEditClean()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        var provider = new DelayedChatProvider();
        using var profileService = CreateProfileService(scope, extensions);
        var profile = await profileService.CreateProfileAsync("Profile");
        extensions.AddProvider(RegressionTestBindings.ChatProviders, provider);
        profileService.SaveProfile(
            profile.ProfileId,
            profile.DisplayName,
            profile.Description,
            profile.Instructions,
            provider.Descriptor.ProviderId,
            "model",
            embeddingProviderId: null,
            embeddingModelId: null);
        using var viewModel = RegressionTestAppViews.Profiles(profileService);
        var initialization = viewModel.InitializeAsync();
        var concurrentInitialization = viewModel.InitializeAsync();
        Assert.True(
            await Task.WhenAny(provider.LoadStarted.Task, initialization).WaitAsync(TestContext.Current.CancellationToken)
                == provider.LoadStarted.Task,
            $"Initialization completed before model hydration started: {viewModel.StatusText}");

        var adapter = Adapt(viewModel);
        AdaptiveEditorLifecycleContract.SharedInitialization(adapter, provider.LoadCount);
        AdaptiveEditorLifecycleContract.HydrationBlocksMutation(adapter);
        Assert.True(viewModel.IsHydrating);
        Assert.False(viewModel.IsEditorEnabled);
        Assert.False(viewModel.CanNavigateProfiles);
        Assert.False(viewModel.SaveProfileCommand.CanExecute(null));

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
    public async Task CompactLayout_NullSelectionClearsInflightHydrationState()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        var provider = new DelayedChatProvider();
        using var profileService = CreateProfileService(scope, extensions);
        var profile = await profileService.CreateProfileAsync("Profile");
        extensions.AddProvider(RegressionTestBindings.ChatProviders, provider);
        profileService.SaveProfile(
            profile.ProfileId,
            profile.DisplayName,
            profile.Description,
            profile.Instructions,
            provider.Descriptor.ProviderId,
            "model",
            embeddingProviderId: null,
            embeddingModelId: null);
        using var viewModel = RegressionTestAppViews.Profiles(profileService);
        var initialization = viewModel.InitializeAsync();
        Assert.True(
            await Task.WhenAny(provider.LoadStarted.Task, initialization).WaitAsync(TestContext.Current.CancellationToken)
                == provider.LoadStarted.Task,
            $"Initialization completed before model hydration started: {viewModel.StatusText}");
        Assert.True(viewModel.IsHydrating);

        viewModel.IsCompactLayout = true;

        Assert.Null(viewModel.SelectedProfile);
        Assert.False(viewModel.IsHydrating);
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.CanNavigateProfiles);
        Assert.True(viewModel.ShowCompactList);

        provider.Models.SetResult([new AgentModelDescriptor("model", "Model", 16_000, 2_000)]);
        await initialization;

        Assert.False(viewModel.IsHydrating);
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.CanNavigateProfiles);
        Assert.Null(viewModel.SelectedProfile);
    }

    [AvaloniaFact]
    public async Task RuntimeOutageBanner_IsSharedByCompactListAndEditorAndClearsOnRecovery()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        using var profileService = CreateProfileService(scope, extensions);
        var profile = await profileService.CreateProfileAsync("Profile");
        using var viewModel = RegressionTestAppViews.Profiles(profileService);
        using var view = new AgentProfilesView { DataContext = viewModel };
        var window = new Window { Width = 480, Height = 640, Content = view };
        window.Show();
        try
        {
            await viewModel.InitializeAsync();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Assert.True(viewModel.IsCompactLayout);
            Assert.True(viewModel.ShowCompactList);

            viewModel.RuntimeNoticeText = "Agent Runtime is unavailable. Reconnecting...";
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            var banner = Assert.IsType<Border>(view.FindControl<Border>("ProfileRuntimeNoticeBanner"));
            Assert.True(banner.IsVisible);
            Assert.Single(
                view.GetVisualDescendants().OfType<Border>(),
                control => control.Name == "ProfileRuntimeNoticeBanner");

            viewModel.ActivateProfile(viewModel.Profiles.Single(item => item.ProfileId == profile.ProfileId));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Assert.True(viewModel.ShowCompactEditor);
            Assert.True(banner.IsVisible);
            Assert.Same(banner, view.FindControl<Border>("ProfileRuntimeNoticeBanner"));

            viewModel.RuntimeNoticeText = string.Empty;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Assert.False(banner.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CapabilityGroupCheckbox_TracksChildrenAndSurvivesEquivalentRefreshWithoutLosingFocus()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var extensions = new RegressionTestExtensionCatalog();
        using var profileService = CreateProfileService(scope, extensions);
        _ = await profileService.CreateProfileAsync("Profile");
        using var model = RegressionTestAppViews.Profiles(profileService);
        await model.InitializeAsync();
        var groupDefinition = new AppPresentation.CapabilityGroupDefinition("files", "Files", null, 10, AllowsBulkSelection: true);
        var definitions = new[]
        {
            new AppPresentation.CapabilityOptionDefinition("local", "tool", "read", "files", "Read", null, "", true, groupDefinition),
            new AppPresentation.CapabilityOptionDefinition("local", "tool", "write", "files", "Write", null, "", true, groupDefinition),
            new AppPresentation.CapabilityOptionDefinition("package", "tool-group", "server", "mcp", "Server", null, "", true,
                new AppPresentation.CapabilityGroupDefinition("mcp", "MCP servers", null, 20)),
        };
        model.Capabilities.Load(definitions, [new("tool", "read", "files")]);
        foreach (var option in model.Capabilities.Options) model.LocalTools.Add(option);
        foreach (var group in model.Capabilities.Groups) model.CapabilityGroups.Add(group);
        using var view = new AgentProfilesView { DataContext = model };
        var window = new Window { Width = 1100, Height = 900, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            var toggle = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(),
                checkbox => checkbox.Classes.Contains("capability-group-toggle") && checkbox.IsEffectivelyVisible);
            Assert.Contains(view.GetVisualDescendants().OfType<CheckBox>(),
                checkbox => checkbox.Classes.Contains("capability-group-toggle") && !checkbox.IsEffectivelyVisible);
            var children = view.GetVisualDescendants().OfType<CheckBox>()
                .Where(checkbox => checkbox.DataContext is AppPresentation.CapabilityOptionState { Kind: "tool" }).ToArray();
            Assert.Equal(2, children.Length);
            Assert.Null(toggle.IsChecked);

            toggle.IsChecked = true;
            Assert.All(children, checkbox => Assert.True(checkbox.IsChecked));
            Assert.True(model.IsDirty);
            children[0].IsChecked = false;
            Assert.Null(toggle.IsChecked);
            toggle.IsChecked = false;
            Assert.All(children, checkbox => Assert.False(checkbox.IsChecked));

            var name = view.FindControl<TextBox>("ProfileDisplayNameTextBox")!;
            Assert.True(name.Focus());
            name.SelectionStart = 1;
            name.SelectionEnd = 4;
            model.Capabilities.Reconcile(definitions.Select(definition => definition with { }));
            window.UpdateLayout();

            Assert.True(name.IsFocused);
            Assert.Equal(1, name.SelectionStart);
            Assert.Equal(4, name.SelectionEnd);
            Assert.Same(toggle, Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(),
                checkbox => checkbox.Classes.Contains("capability-group-toggle") && checkbox.IsEffectivelyVisible));
            Assert.All(children, checkbox => Assert.Contains(checkbox, view.GetVisualDescendants()));
            UiCapture.Save(window, "agents-capabilities");
            var editorScroll = view.FindControl<TextBox>("ProfileDisplayNameTextBox")!.GetVisualAncestors().OfType<ScrollViewer>().First();
            editorScroll.Offset = new Avalonia.Vector(0, editorScroll.Extent.Height);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            UiCapture.Save(window, "agents-capability-groups");
        }
        finally { window.Close(); }
    }

    private static AgentProfileService CreateProfileService(
        RegressionTestPackageScope scope,
        RegressionTestExtensionCatalog extensionCatalog)
    {
        var store = new AgentLocalStore(scope.Context);
        var sessionService = new AgentSessionService(store, extensionCatalog.SessionCleaners);
        var workspaceService = new AgentWorkspaceService(store, extensionCatalog.SessionCleaners, sessionService);
        var toolService = new AgentToolService(
            sessionService,
            workspaceService,
            new AgentExecutionTargetService(extensionCatalog.ExecutionTargets),
            extensionCatalog.ToolSources,
            extensionCatalog.ObservedToolExecutions);
        return extensionCatalog.CreateProfileService(store, toolService);
    }

    private static IAdaptiveEditorLifecycleAdapter Adapt(AgentProfilesViewModel viewModel)
        => new DelegateAdaptiveEditorLifecycleAdapter(
            "Profiles",
            () => new AdaptiveEditorSnapshot(
                viewModel.IsHydrating,
                viewModel.SaveProfileCommand.CanExecute(null),
                viewModel.IsBusy,
                viewModel.IsDirty,
                viewModel.SelectedProfile?.ProfileId,
                viewModel.DisplayName,
                PublicationCount: 0),
            viewModel);

    private sealed class ReviewSkills : IAgentProfileSelectableCapabilityProvider
    {
        public string ProviderId => "review.skills";
        public string DisplayName => "Review skills";
        public AgentProfileSelectableCapabilityRequest? LastRequest { get; private set; }

        public ValueTask<IReadOnlyList<AgentProfileSelectableCapabilityDescriptor>> ListCapabilitiesAsync(
            AgentProfileSelectableCapabilityRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return ValueTask.FromResult<IReadOnlyList<AgentProfileSelectableCapabilityDescriptor>>(
            [
                new("skill", "tests", ProviderId, "Test coverage", "Find changes that need tests."),
                new("skill", "docs", ProviderId, "Documentation", "Check examples and links."),
            ]);
        }
    }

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
