extern alias AgentApp;

using AgentApp::Sunder.Package.Agent.PackageViews;
using AgentApp::Sunder.Package.Agent.Shared.PackageViews;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Tests;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using Xunit;
using AgentChatSelectionStateService = AgentApp::Sunder.Package.Agent.Services.AgentChatSelectionStateService;
using AgentToolPresentationService = AgentApp::Sunder.Package.Agent.Services.AgentToolPresentationService;
using AppRuntime = AgentApp::Sunder.Package.Agent.Runtime;
using AppOwner = AgentApp::Sunder.Generated.Packages.Younics_Ai_Agent_Services.IAgentRuntimeService;
using static Sunder.Package.Agent.Presentation.Tests.RenderedChatFixture;
using static Sunder.Package.Agent.Presentation.Tests.RenderedTranscriptGeometry;
using static Sunder.Package.Agent.Presentation.Tests.RenderedViewComposition;
using static Sunder.Package.Agent.Presentation.Tests.RenderedViewWaits;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed class AgentChatLayoutTests
{
    private static void AssertCompactToolbar(AgentChatView view, Control agent)
    {
        var toolbar = Assert.IsType<Grid>(agent.Parent);
        var controls = toolbar.GetVisualDescendants().OfType<Control>()
            .Where(item => item.IsEffectivelyVisible &&
                           (item.Classes.Contains("composer-action") || item.Classes.Contains("composer-select")))
            .ToArray();
        Assert.Contains(agent, controls);
        Assert.DoesNotContain(toolbar.GetVisualDescendants(), item => item is CheckBox);
        var size = Assert.Single(controls.OfType<ToggleButton>(), button => button.Classes.Contains("composer-action"));
        var icon = Assert.IsType<Avalonia.Controls.Shapes.Path>(size.Content);
        Assert.NotNull(icon.Data);
        if (size.IsChecked == true)
        {
            Assert.Equal("Collapse composer", AutomationProperties.GetName(size));
            Assert.Same(Application.Current!.Resources["Sunder.Brush.Accent"], size.Presenter!.Background);
            Assert.Same(Application.Current.Resources["Sunder.Brush.Foreground.OnAccent"], icon.Stroke);
        }
        var top = toolbar.TranslatePoint(agent.Bounds.TopLeft, view)!.Value.Y;
        var right = 0d;
        foreach (var control in controls)
        {
            // Check the arranged bounds independently of the button's press animation.
            var parent = Assert.IsAssignableFrom<Panel>(control.Parent);
            var position = parent.TranslatePoint(control.Bounds.TopLeft, view)!.Value;
            Assert.Equal(top, position.Y);
            Assert.InRange(position.X - right, 4, 9);
            Assert.InRange(control.Bounds.Width, control == agent ? 76 : 36, view.Bounds.Width);
            right = position.X + control.Bounds.Width;
        }
        Assert.InRange(view.Bounds.Width - right, 0, 9);
    }

    [AvaloniaFact]
    public async Task ChatAgentPickerIncludesCheckoutFilesAndRestoresFlatListWhenSwitchingWorkspaces()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profiles = services.ProfileService;
        var other = Assert.Single(services.SessionService.ListSessions()).WorkspaceId;
        var workspace = services.WorkspaceService.CreateWorkspace("Game studio").WorkspaceId;
        var root = Directory.CreateDirectory(Path.Combine(scope.RootPath, "project")).FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
        services.WorkspaceService.SaveWorkspaceAggregate(workspace, "Game studio", null,
            [new("project", workspace, root, true, 0, default, default)], [], null);
        services.SessionService.CreateSession("Review gameplay changes", workspaceId: workspace);
        await new AgentChatSelectionStateService(scope.Context).SaveSelectedWorkspaceIdAsync(workspace);
        var global = await profiles.CreateProfileAsync("Reviewer");
        var local = await profiles.CreateWorkspaceProfileAsync(workspace);
        profiles.SaveProfile(WorkspaceProfileId.ForEdit(local), "Reviewer", null, null, null, null, null, null);
        var developer = await profiles.CreateWorkspaceProfileAsync(workspace);
        profiles.SaveProfile(WorkspaceProfileId.ForEdit(developer), "Game developer", null, null, null, null, null, null);
        await File.WriteAllTextAsync(Path.Combine(root, ".sunder", "agents", "scout.json"), """{"displayName":"Scout"}""");
        using var view = CreateAgentChatView(scope, services, profiles);
        var window = new Window { Width = 740, Height = 580, Content = view };
        window.Show();
        try
        {
            async Task Layout() => await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            async Task Click(Control control)
            {
                var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await Layout();
            }
            Control Picker() => Assert.Single(view.GetVisualDescendants().OfType<Control>(),
                c => c.IsEffectivelyVisible && c.Classes.Contains("composer-agent"));
            MenuItem[] Rows() => window.GetVisualDescendants().OfType<MenuItem>().Where(i => i.IsEffectivelyVisible).ToArray();
            await view.OnNavigatedToAsync(new PackageViewNavigationContext("younics.ai.agent.chat", new Dictionary<string, string?>()));
            var model = Assert.IsType<AgentChatViewModel>(view.DataContext);
            await Layout();
            var initial = model.SelectedProfile!.ProfileId;
            Assert.Contains(profiles.ListProfiles(), p => p.ProfileId == initial);
            await Click(Assert.IsType<DropDownButton>(Picker()));
            var rows = Rows();
            Assert.Equal(7, rows.Length);
            Assert.Equal("Workspace", Assert.IsType<TextBlock>(rows[0].Header).Text);
            Assert.Equal("Global", Assert.IsType<TextBlock>(rows[4].Header).Text);
            Assert.All(new[] { rows[0], rows[4] }, heading =>
                Assert.False(heading.IsEffectivelyEnabled || heading.Focusable || heading.IsHitTestVisible));
            var flatTemplate = view.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.Classes.Contains("composer-agent")).ItemTemplate;
            Assert.All(rows.Where(r => r.IsEffectivelyEnabled), r =>
            {
                Assert.Same(flatTemplate, r.HeaderTemplate);
                Assert.NotNull(Assert.Single(r.GetVisualDescendants().OfType<Image>()).Source);
            });
            var reviewer = Assert.Single(rows[1..4], r => AutomationProperties.GetName(r) == "Reviewer, Workspace");
            Assert.Contains(rows[1..4], r => AutomationProperties.GetName(r) == "Scout, Workspace");
            Assert.Contains(rows[5..], r => AutomationProperties.GetName(r) == "Reviewer, Global");
            UiCapture.Save(window, "chat-agents");
            await Click(rows[0]);
            Assert.Equal(7, Rows().Length);
            Assert.Equal(initial, model.SelectedProfile?.ProfileId);
            await Click(reviewer);
            Assert.Empty(Rows());
            Assert.Equal(local.ProfileId, model.SelectedProfile?.ProfileId);
            Assert.Equal("Reviewer · Workspace", model.SelectedAgentLabel);
            window.Width = 320;
            await Layout();
            AssertCompactToolbar(view, Picker());
            UiCapture.Save(window, "chat-workspace-narrow");
            window.Width = 430;
            model.IsComposerExpanded = true;
            await Layout();
            AssertCompactToolbar(view, Picker());
            await Click(Picker());
            UiCapture.Save(window, "chat-agents-compact");
            await Click(Rows().Single(r => AutomationProperties.GetName(r) == "Reviewer, Global"));
            Assert.Equal(global.ProfileId, model.SelectedProfile?.ProfileId);
            Assert.Equal("Reviewer", model.SelectedAgentLabel);
            await Click(Picker());
            var current = profiles.GetProfile(developer.ProfileId)!;
            profiles.SaveProfile(WorkspaceProfileId.ForEdit(current), "Level designer", null, null, null, null, null, null);
            await WaitUntilAsync(() => model.Profiles.Any(p => p.DisplayName == "Level designer"));
            await Layout();
            Assert.Empty(Rows());
            await Click(Picker());
            await Click(Rows().Single(r => AutomationProperties.GetName(r) == "Reviewer, Workspace"));
            Assert.Equal(local.ProfileId, model.SelectedProfile?.ProfileId);
            await Click(Picker());
            model.SelectedWorkspace = model.Workspaces.Single(w => w.WorkspaceId == other);
            await WaitUntilAsync(() => !model.HasWorkspaceAgents && model.SelectedSession?.Session.WorkspaceId == other);
            await Layout();
            Assert.Empty(Rows());
            Assert.Contains(profiles.ListProfiles(), p => p.ProfileId == model.SelectedProfile?.ProfileId);
            var flat = Assert.IsAssignableFrom<ComboBox>(Picker());
            Assert.Equal(2, flat.Items.Count);
            Assert.Same(model.SelectedProfile, flat.SelectedItem);
            flat.IsDropDownOpen = true;
            await Layout();
            UiCapture.Save(window, "chat-agents-global");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task AgentSettings_HideAndRestoreRulesAndUpdateCachedChatEnterBehavior()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profiles = services.ProfileService;
        var permissions = new AgentPermissionService(services.SessionService.Store, services.ExtensionCatalog.PermissionSurfaces);
        var gateway = AgentRoleBoundary.As<AppRuntime.IAgentPermissionGateway>(permissions);
        var selection = new AgentChatSelectionStateService(scope.Context);
        using var chat = RegressionTestAppViews.Chat(profiles, services.WorkspaceService, services.SessionService,
            permissions, NoOpRunGateway.Instance, selection);
        await chat.InitializeAsync();
        Assert.True(chat.IsSendOnEnterEnabled);
        using var settings = new AgentPermissionsView(gateway, scope.Context, NullPackageNotificationService.Instance, selection);
        var model = Assert.IsType<AgentPermissionsViewModel>(settings.DataContext);
        var navigation = new PackageViewNavigationContext("settings:younics.ai.agent.permissions", new Dictionary<string, string?>());
        await model.PrepareNavigationAsync(navigation);
        var window = new Window { Width = 700, Height = 520, Content = settings };
        window.Show();
        try
        {
            async Task Layout() => await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            await Layout();
            var controls = settings.GetVisualDescendants().OfType<Control>().ToArray();
            var mode = Assert.Single(controls.OfType<CheckBox>(), c => c.Content is "Unrestricted Mode");
            var enter = Assert.Single(controls.OfType<CheckBox>(), c => c.Content is "Send with Enter");
            var rules = Assert.Single(controls.OfType<ListBox>(), c => c.Classes.Contains("permission-rows"));
            var reset = Assert.Single(controls.OfType<Button>(), b => b.Command == model.ResetToPackageDefaultsCommand);
            Assert.True(enter.IsChecked);
            Assert.True(mode.IsChecked);
            Assert.False(rules.IsEffectivelyVisible);
            Assert.False(reset.IsEffectivelyVisible);
            UiCapture.Save(window, "agent-settings-default");
            mode.IsChecked = false;
            enter.IsChecked = false;
            await Layout();
            Assert.True(rules.IsEffectivelyVisible);
            Assert.True(reset.IsEffectivelyVisible);
            var row = Assert.Single(model.Rows);
            row.SelectedDecision = AgentApp::Sunder.Package.Agent.Contracts.Models.AgentPermissionDecision.Deny;
            await model.SaveCommand.ExecuteAsync(null);
            await Layout();
            Assert.False(chat.IsSendOnEnterEnabled);
            Assert.False(permissions.GetSessionState(Guid.Empty).IsUnrestrictedModeEnabled);
            var saved = Assert.Single(permissions.ListOverrides());
            Assert.Equal(AgentPermissionDecision.Deny, saved.Decision);
            UiCapture.Save(window, "agent-settings-rules");
            window.Width = 320;
            await Layout();
            UiCapture.Save(window, "agent-settings-narrow");
            mode.IsChecked = true;
            await model.SaveCommand.ExecuteAsync(null);
            Assert.True(permissions.GetSessionState(Guid.Empty).IsUnrestrictedModeEnabled);
            Assert.Equal(saved, Assert.Single(permissions.ListOverrides()));
            using var reopened = new AgentPermissionsViewModel(gateway, scope.Context, NullPackageNotificationService.Instance);
            await reopened.PrepareNavigationAsync(navigation);
            Assert.False(reopened.IsSendOnEnterEnabled);
            Assert.True(reopened.IsUnrestrictedModeEnabled);
            reopened.IsUnrestrictedModeEnabled = false;
            Assert.Equal(row.SelectedDecision, Assert.Single(reopened.Rows).SelectedDecision);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ChatRoutesWebLinksWithoutPassingSessionAuthorityAndAllowsExternalFallback()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profiles = services.ProfileService;
        var shell = new CapturingHistoryShellViewService();
        AgentChatViewModel Chat(IPackageShellViewService? views) => RegressionTestAppViews.Chat(profiles,
            services.WorkspaceService, services.SessionService, NoOpPermissionGateway.Instance, new RecordingBusyGateway(),
            shellViewService: views);
        using var model = Chat(shell);
        Assert.False(await model.OpenBrowserLinkAsync(new Uri("file:///tmp/index.html"), default));
        Assert.False(await model.OpenBrowserLinkAsync(new Uri("https://user:secret@example.org/"), default));
        Assert.Null(shell.OpenedViewId);
        var link = new Uri("https://example.org/page?q=one%20two#section");
        Assert.True(await model.OpenBrowserLinkAsync(link, default));
        Assert.Equal("younics.ai.agent.tools.browser.tabs", shell.OpenedViewId);
        Assert.Equal(new KeyValuePair<string, string?>("openUrl", link.AbsoluteUri), Assert.Single(shell.Parameters!));
        using var unavailable = Chat(null);
        Assert.False(await unavailable.OpenBrowserLinkAsync(link, default));

        var routed = new Uri("https://example.org/transcript");
        var session = Assert.Single(services.SessionService.ListSessions());
        services.SessionService.AppendTextTurn(session.SessionId, AgentMessageRole.Assistant, $"[Read more]({routed})");
        using var view = new AgentChatView(Chat(shell));
        var window = new Window { Width = 760, Height = 540, Content = view };
        window.Show();
        try
        {
            await view.OnNavigatedToAsync(new PackageViewNavigationContext("younics.ai.agent.chat", new Dictionary<string, string?>()));
            await WaitForVisibleMarkdownToSettleAsync(view);
            var text = Assert.Single(view.GetVisualDescendants().OfType<LiveMarkdown.Avalonia.MarkdownTextBlock>(),
                block => block.Inlines?.Text == "Read more");
            var click = new LiveMarkdown.Avalonia.LinkClickedEventArgs(
                LiveMarkdown.Avalonia.MarkdownTextBlock.LinkClickEvent, text, routed);
            text.RaiseEvent(click);
            Assert.True(click.Handled);
            await WaitUntilAsync(() => shell.Parameters?["openUrl"] == routed.AbsoluteUri);
            Assert.Single(shell.Parameters!);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SessionPackageAccessEditorGrantsAndRevokesThroughTheOwnerForTheDisplayedSession()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var catalog = new RegressionTestExtensionCatalog();
        await using var runtime = RegressionTestRuntime.Create(scope.Context, catalog);
        var owner = (AgentOwnerRuntimeProvider)runtime.GetService(typeof(AgentOwnerRuntimeProvider))!;
        catalog.AddGeneratedProvider("younics.ai.agent", owner, owner.CreateSunderRpcProviderRegistration());
        var rpc = catalog.RpcForCaller("younics.ai.agent");
        await using var receiver = new GeneratedServiceTestScope(rpc);
        var owners = receiver.Providers<AppOwner>();
        await using var gateway = new AppRuntime.AgentAppRuntimeGateway(Assert.Single((await owners.ListAsync()).Providers).Service,
            new AppRuntime.AgentOwnerResources(owners, rpc));
        using var view = RegressionTestAppViews.ChatView(gateway, gateway, gateway, gateway, gateway,
            new AgentChatSelectionStateService(scope.Context), new AgentToolPresentationService(), gateway, null!, gateway,
            NullPackageNotificationService.Instance);
        var window = new Window { Width = 700, Height = 750, Content = view };
        window.Show();
        try
        {
            await view.OnNavigatedToAsync(new PackageViewNavigationContext("younics.ai.agent.chat", new Dictionary<string, string?>()));
            var model = Assert.IsType<AgentChatViewModel>(view.DataContext);
            var item = Assert.IsType<AgentSessionListItemViewModel>(model.SelectedSession);
            Assert.False(model.OpenPackageAccessCommand.CanExecute(new AgentSessionListItemViewModel(
                item.Session with { ParentSessionId = Guid.NewGuid() })));
            Assert.True(model.OpenPackageAccessCommand.CanExecute(item));
            await model.OpenPackageAccessCommand.ExecuteAsync(item);
            Assert.True(model.IsPackageAccessVisible);
            Assert.Equal("No packages have access.", model.PackageAccessSummary);
            const string package = "example.automation";
            var input = Assert.Single(view.GetVisualDescendants().OfType<TextBox>(), box => Equals(box.PlaceholderText, "Package ID"));
            input.Text = package;
            var sessions = (AgentSessionService)runtime.GetService(typeof(AgentSessionService))!;
            foreach (var (label, summary) in new[] { ("Allow queue", "queue only"), ("Allow queue and steer", "queue and steer"), ("Revoke", "") })
            {
                var button = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                    button => button.IsEffectivelyVisible && Equals(button.Content, label));
                button.Command!.Execute(button.CommandParameter);
                await WaitUntilAsync(() => model.PackageAccessSummary == (summary.Length == 0 ? "No packages have access." : $"{package} — {summary}"));
                var grants = sessions.Store.GetSubmissionGrants(item.SessionId);
                if (label == "Revoke") Assert.Empty(grants);
                else Assert.Equal(new AgentSessionInputGrant(package, label == "Allow queue and steer"), Assert.Single(grants));
            }
            model.ClosePackageAccessCommand.Execute(null);
            Assert.False(model.IsPackageAccessVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyComposerSendsChosenActionForTheDisplayedRevision(bool expanded)
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profileService = services.ProfileService;
        var session = Assert.Single(services.SessionService.ListSessions());
        services.SessionService.SaveCheckpoint(session.SessionId, 3, AgentRunStatus.Running, "Displayed run");
        var gateway = new RecordingBusyGateway();
        var selection = new AgentChatSelectionStateService(scope.Context);
        using var view = RegressionTestAppViews.ChatView(profileService, services.WorkspaceService, services.SessionService,
            NoOpPermissionGateway.Instance, gateway, selection, new AgentToolPresentationService(),
            new AgentExecutionTargetWarmupService(services.WorkspaceService, services.TargetService), null!,
            new AgentAttachmentService(scope.Context), NullPackageNotificationService.Instance);
        var window = new Window { Width = 700, Height = 750, Content = view };
        window.Show();
        try
        {
            await view.OnNavigatedToAsync(new PackageViewNavigationContext("younics.ai.agent.chat", new Dictionary<string, string?>()));
            var model = Assert.IsType<AgentChatViewModel>(view.DataContext);
            model.IsComposerExpanded = expanded;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            var toolbar = view.GetVisualDescendants().OfType<Control>().Where(item => item.IsEffectivelyVisible).ToArray();
            var agent = Assert.Single(toolbar.OfType<ComboBox>(), item => AutomationProperties.GetName(item) == "Agent");
            var attach = Assert.Single(toolbar.OfType<Button>(), item => AutomationProperties.GetName(item) == "Attach files");
            var stop = Assert.Single(toolbar.OfType<Button>(), item => item.Command == model.StopRunCommand);
            var actions = Assert.IsType<StackPanel>(stop.Parent);
            var mode = Assert.Single(actions.Children.OfType<ComboBox>(), item => AutomationProperties.GetName(item) == "Message delivery");
            var send = Assert.Single(actions.Children.OfType<Button>(), item => item.Command == model.SendMessageCommand);
            var editor = Assert.Single(toolbar.OfType<TextBox>(), item => item.Classes.Contains("composer-input"));
            Assert.DoesNotContain(toolbar.OfType<Button>(), item => item.Content is "Clear" or "Steer" or "Queue" or "Replace");
            Assert.DoesNotContain(toolbar.OfType<Button>(), button => button.Content is "∞" or "↵");
            async Task CheckActionAsync(Button expected)
            {
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
                Assert.Same(expected, Assert.Single(actions.Children.OfType<Button>(), b => b.IsEffectivelyVisible));
                var agentPosition = agent.TranslatePoint(default, view)!.Value;
                var buttonPosition = expected.TranslatePoint(default, view)!.Value;
                Assert.True(agent.Bounds.Width > 0 && agentPosition.X >= 0);
                Assert.Equal(expected == send && model.IsSelectedSessionRunActive, mode.IsEffectivelyVisible);
                if (mode.IsEffectivelyVisible)
                {
                    var modePosition = mode.TranslatePoint(default, view)!.Value;
                    Assert.Equal(agentPosition.Y, modePosition.Y);
                    Assert.InRange(modePosition.X - agentPosition.X - agent.Bounds.Width, 0, 9);
                    Assert.InRange(buttonPosition.X - modePosition.X - mode.Bounds.Width, 0, 9);
                }
                Assert.InRange(view.Bounds.Width - buttonPosition.X - expected.Bounds.Width, 0, 10);
                if (window.Width <= 390) AssertCompactToolbar(view, agent);
            }
            await CheckActionAsync(stop);
            var stopPosition = stop.TranslatePoint(default, view);
            Assert.Equal(["Steer", "Queue", "Replace"], mode.Items.Cast<AgentMessageMode>().Select(option => option.Name));
            Assert.Equal("Steer", model.SelectedMessageMode.Name);
            UiCapture.Save(window, expanded ? "composer-expanded" : "composer-collapsed");
            editor.Text = " \n ";
            await CheckActionAsync(stop);
            Assert.False(model.SendMessageCommand.CanExecute(null));
            editor.Text = "Check the workspace files";
            await CheckActionAsync(send);
            Assert.Equal(stopPosition, send.TranslatePoint(default, view));
            UiCapture.Save(window, expanded ? "composer-expanded-send" : "composer-collapsed-send");
            editor.Text = "";
            await CheckActionAsync(stop);
            // The live cache can be ahead of the last revision applied to the control.
            services.SessionService.Store.SaveCheckpoint(session.SessionId, 4, AgentRunStatus.Running, "Newer run");
            foreach (var kind in new[] { AgentRunCommandKind.Steer, AgentRunCommandKind.Queue, AgentRunCommandKind.Replace })
            {
                Assert.False(send.IsEffectivelyEnabled);
                model.DraftMessage = $"Draft for {kind}";
                var count = gateway.Commands.Count;
                mode.SelectedItem = mode.Items.Cast<AgentMessageMode>().Single(option => option.Name == kind.ToString());
                Assert.Equal(count, gateway.Commands.Count);
                Assert.True(send.IsEffectivelyEnabled);
                await CheckActionAsync(send);
                if (kind == AgentRunCommandKind.Queue)
                {
                    Assert.True(model.IsSendOnEnterEnabled);
                    editor.Focus();
                    window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, "\r");
                    window.KeyRelease(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, "\r");
                    Assert.Equal(count, gateway.Commands.Count);
                    await selection.SaveSendOnEnterAsync(false, CancellationToken.None);
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                    Assert.Equal(count, gateway.Commands.Count);
                    await selection.SaveSendOnEnterAsync(true, CancellationToken.None);
                    model.DraftMessage = $"Draft for {kind}";
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                }
                else
                {
                    var center = send.TranslatePoint(new Point(send.Bounds.Width / 2, send.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(center, MouseButton.Left);
                    window.MouseUp(center, MouseButton.Left);
                }
                await WaitUntilAsync(() => gateway.Commands.Count == count + 1);
                var submission = model.SendMessageCommand.ExecutionTask!;
                if (kind == AgentRunCommandKind.Replace)
                {
                    Assert.Equal("Steer", model.SelectedMessageMode.Name);
                    model.DraftMessage = "Keep typing while the reply is in flight";
                    Assert.False(send.IsEffectivelyEnabled);
                    gateway.ConfirmReplace.TrySetResult();
                    await submission.WaitAsync(TimeSpan.FromSeconds(10));
                    await WaitUntilAsync(() => send.IsEffectivelyEnabled);
                    Assert.Equal("Keep typing while the reply is in flight", model.DraftMessage);
                }
                else
                {
                    // Clearing the accepted draft precedes releasing this session's
                    // submission slot. The next action must observe both changes.
                    await submission.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Empty(model.DraftMessage);
                    await CheckActionAsync(stop);
                }
                var request = gateway.Commands[^1];
                Assert.Equal(kind, request.Kind);
                Assert.Equal(3, request.ExpectedRunRevision);
                Assert.Equal(session.SessionId, request.SessionId);
                Assert.Equal($"Draft for {kind}", request.UserMessage);
            }
            Assert.Equal(3, gateway.Commands.Select(command => command.UserTurnId).Distinct().Count());
            var queued = gateway.Commands.Single(command => command.Kind == AgentRunCommandKind.Queue);
            gateway.InputStatus = new(0, 1, AgentInputState.Pending,
                [new(queued.UserTurnId!.Value, AgentInputMode.Queue, queued.UserMessage!)]);
            services.SessionService.SaveCheckpoint(session.SessionId, 4, AgentRunStatus.Completed, "Between queued turns");
            await WaitUntilAsync(() => !model.IsSelectedSessionRunActive);
            await CheckActionAsync(send);
            Assert.Equal("Queue", Assert.IsType<AgentMessageMode>(mode.SelectedItem).Name);
            Assert.False(mode.IsEffectivelyEnabled);
            Assert.True(send.IsEffectivelyEnabled);
            var pending = Assert.IsType<AgentPendingMessageRowViewModel>(model.TranscriptItems[^2]);
            Assert.Equal(queued.UserTurnId, pending.RowId);
            Assert.Equal(queued.UserMessage, pending.Content);
            Assert.StartsWith("You · Today,", pending.MessageHeaderText);
            Assert.EndsWith(" · Queued", pending.MessageHeaderText);
            Assert.IsType<AgentTranscriptTailSentinelRowViewModel>(model.TranscriptItems[^1]);
            await model.SendMessageCommand.ExecuteAsync(null);
            Assert.Equal(AgentRunCommandKind.Queue, gateway.Commands[3].Kind);
            Assert.Equal(4, gateway.Commands[3].ExpectedRunRevision);
            gateway.InputStatus = null;
            services.SessionService.SaveCheckpoint(session.SessionId, 5, AgentRunStatus.Running, "Running queued turn");
            await WaitUntilAsync(() => model.IsSelectedSessionRunActive);
            window.Width = 320;
            await CheckActionAsync(stop);
            Assert.False(attach.IsEffectivelyVisible);
            UiCapture.Save(window, expanded ? "composer-narrow-expanded" : "composer-narrow-collapsed");
            editor.Text = "Next message";
            await CheckActionAsync(send);
            Assert.True(agent.Bounds.Width >= 110);
            UiCapture.Save(window, expanded ? "composer-narrow-expanded-send" : "composer-narrow-collapsed-send");
            window.Width = 390;
            mode.SelectedItem = mode.Items.Cast<AgentMessageMode>().Single(option => option.Name == "Replace");
            await CheckActionAsync(send);
            UiCapture.Save(window, expanded ? "composer-phone-expanded-send" : "composer-phone-collapsed-send");
            editor.Text = "";
            await CheckActionAsync(stop);
            services.SessionService.SaveCheckpoint(session.SessionId, 5, AgentRunStatus.Completed, "Idle");
            await WaitUntilAsync(() => send.IsEffectivelyVisible && !stop.IsEffectivelyVisible);
            Assert.False(mode.IsEffectivelyVisible);
            editor.Text = "New turn";
            Assert.False(mode.IsVisible);
            Assert.Empty(model.TranscriptItems.OfType<AgentPendingMessageRowViewModel>());
            Assert.False(stop.IsEffectivelyVisible);
            Assert.True(send.IsEffectivelyVisible);
            await CheckActionAsync(send);
            Assert.True(attach.IsEffectivelyVisible && attach.IsEffectivelyEnabled);
            UiCapture.Save(window, expanded ? "composer-phone-expanded" : "composer-phone-collapsed");

            double Gap(Control above, Control below) =>
                below.TranslatePoint(default, view)!.Value.Y - above.TranslatePoint(default, view)!.Value.Y - above.Bounds.Height;
            Assert.InRange(Gap(editor, agent), 7, 9);
            await model.AddAttachmentUploadsAsync([new("notes.txt", "text/plain", [65])]);
            await CheckActionAsync(send);
            var tray = Assert.Single(view.GetVisualDescendants().OfType<Border>(),
                item => item.IsEffectivelyVisible && item.Classes.Contains("attachment-tray"));
            Assert.InRange(Gap(editor, tray), 7, 9);
            Assert.InRange(Gap(tray, agent), 7, 9);
            UiCapture.Save(window, expanded ? "composer-attachment-expanded" : "composer-attachment-collapsed");
            model.RemovePendingAttachmentCommand.Execute(Assert.Single(model.PendingAttachments));
            await CheckActionAsync(send);
            Assert.InRange(Gap(editor, agent), 7, 9);

            if (!expanded)
            {
                var height = editor.Bounds.Height;
                Assert.InRange(height, 40, 52);
                editor.Text = "First line\nSecond line\nThird line\nFourth line";
                await CheckActionAsync(send);
                Assert.True(editor.Bounds.Height > height);
            }
            window.Width = 320;
            model.PendingRollbackTurnId = Guid.NewGuid();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            AssertCompactToolbar(view, agent);
            Assert.True(Assert.Single(actions.Children.OfType<Button>(), b => b.Command == model.CancelRollbackCommand).IsEffectivelyVisible);
            UiCapture.Save(window, expanded ? "composer-rollback-expanded" : "composer-rollback-collapsed");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SteeringTakesItsDeliveredPositionWhileQueuedMessagesStayBelowNewActivity()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profiles = services.ProfileService;
        var sessions = services.SessionService;
        var session = Assert.Single(sessions.ListSessions());
        var lease = new AgentDurableRunLease(sessions.Store.ReserveRun(session.SessionId, session.ProfileId!, "Current run"));
        Assert.NotNull(sessions.TryTransitionRun(lease, AgentRunStatus.Running, "Working"));
        AgentInputReceipt Submit(AgentInputMode mode, string text) => sessions.Store.SubmitSessionInput(
            "", Guid.NewGuid(), session.SessionId, session.ProfileId!, session.WorkspaceId!, mode, lease.Key.RunRevision, text);
        var steer = Submit(AgentInputMode.Steer, "Follow up on this run");
        var queued = Submit(AgentInputMode.Queue, "Start another run later");
        var gateway = new RecordingBusyGateway { InputStatus = sessions.Store.GetInputStatus(session.SessionId) };
        using var model = RegressionTestAppViews.Chat(profiles, services.WorkspaceService, sessions,
            NoOpPermissionGateway.Instance, gateway);
        await model.InitializeAsync();
        Assert.Equal([steer.RequestId, queued.RequestId],
            model.TranscriptItems.OfType<AgentPendingMessageRowViewModel>().Select(row => row.RowId));

        var earlier = sessions.AppendTextTurn(lease, AgentMessageRole.Assistant, "Still answering the previous message");
        Assert.True(sessions.DeliverSteers(lease, completing: false));
        var response = sessions.AppendTextTurn(lease, AgentMessageRole.Assistant, "Response to the steer");
        // Leave the UI's inbox snapshot stale to exercise the arrival order
        // where the real user turn precedes the receipt's session notification.
        await WaitUntilAsync(() => model.TranscriptItems.Any(row => row.RowId == response.TurnId));
        Assert.Equal([earlier.TurnId, steer.RequestId, response.TurnId],
            model.TranscriptItems.OfType<AgentTextTranscriptRowViewModel>().Select(row => row.RowId));
        Assert.Equal(queued.RequestId, Assert.Single(model.TranscriptItems.OfType<AgentPendingMessageRowViewModel>()).RowId);
        Assert.Equal(queued.RequestId, model.TranscriptItems[^2].RowId);
    }

    [AvaloniaFact]
    public async Task ReplaceSelectionBelongsToOneSessionAndRun()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profiles = services.ProfileService;
        var session = Assert.Single(services.SessionService.ListSessions());
        services.SessionService.CreateSession("Other session", workspaceId: session.WorkspaceId, profileId: session.ProfileId);
        foreach (var item in services.SessionService.ListSessions())
            services.SessionService.SaveCheckpoint(item.SessionId, 3, AgentRunStatus.Running, "Active");
        var gateway = new RecordingBusyGateway();
        using var model = RegressionTestAppViews.Chat(profiles, services.WorkspaceService, services.SessionService,
            NoOpPermissionGateway.Instance, gateway);
        await model.InitializeAsync();

        var selected = Assert.IsType<AgentSessionListItemViewModel>(model.SelectedSession);
        var other = Assert.Single(model.Sessions, item => item.SessionId != selected.SessionId);
        var replace = Assert.Single(model.MessageModes, mode => mode.Name == "Replace");
        model.SelectedMessageMode = replace;
        model.SelectedSession = other;
        Assert.Equal("Steer", model.SelectedMessageMode.Name);

        // A new run can arrive without an intervening inactive checkpoint.
        model.SelectedMessageMode = replace;
        void ApplyRun(long revision) => other.ApplyCheckpoint(new(Guid.NewGuid(), other.SessionId, revision,
            AgentApp::Sunder.Package.Agent.Contracts.Models.AgentRunStatus.Running, "Running", DateTimeOffset.UtcNow), markUnread: false);
        ApplyRun(3);
        Assert.Same(replace, model.SelectedMessageMode);
        ApplyRun(4);
        Assert.Equal("Steer", model.SelectedMessageMode.Name);
        Assert.Empty(gateway.Commands);
    }

    private sealed class RecordingBusyGateway : NoOpRunGateway, IAgentBusyInputGateway
    {
        internal List<AgentRunCommand> Commands { get; } = [];
        internal TaskCompletionSource ConfirmReplace { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal AgentSessionInputStatus? InputStatus { get; set; }
        public AgentSessionInputStatus? GetInputStatus(Guid sessionId) => InputStatus;
        public Task SubmitBusyInputAsync(AgentRunCommand command, CancellationToken token)
        {
            Commands.Add(command);
            return command.Kind == AgentRunCommandKind.Replace ? ConfirmReplace.Task.WaitAsync(token) : Task.CompletedTask;
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableQuestion_ComposerCanChooseOrTypeAnAnswerForTheDisplayedCall(bool expanded)
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profileService = services.ProfileService;
        var session = Assert.Single(services.SessionService.ListSessions());
        services.SessionService.SaveCheckpoint(session.SessionId, 3, AgentRunStatus.Running, "Waiting for your answer.");
        var question = new AgentPendingQuestion(Guid.NewGuid(), session.SessionId, Guid.NewGuid(), 3,
            "Which colour should I use?", ["Teal", "Amber"]);
        var gateway = new RecordingQuestionGateway(question);
        using var view = RegressionTestAppViews.ChatView(profileService, services.WorkspaceService, services.SessionService,
            NoOpPermissionGateway.Instance, gateway, new AgentChatSelectionStateService(scope.Context), new AgentToolPresentationService(),
            new AgentExecutionTargetWarmupService(services.WorkspaceService, services.TargetService), null!,
            new AgentAttachmentService(scope.Context), NullPackageNotificationService.Instance);
        var window = new Window { Width = 700, Height = 750, Content = view };
        window.Show();
        try
        {
            await view.OnNavigatedToAsync(new PackageViewNavigationContext("younics.ai.agent.chat", new Dictionary<string, string?>()));
            var model = Assert.IsType<AgentChatViewModel>(view.DataContext);
            model.IsComposerExpanded = expanded;
            model.DraftMessage = "A separate message";
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Assert.Equal(question.Prompt, model.QuestionPrompt);
            Button VisibleButton(Func<Button, bool> matches) =>
                Assert.Single(view.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible && matches(button));
            var submit = VisibleButton(button => Equals(button.Content, "Answer"));
            Assert.False(submit.IsEffectivelyEnabled);
            var choice = VisibleButton(button => Equals(button.CommandParameter, "Amber"));
            choice.Command!.Execute(choice.CommandParameter);
            Assert.Equal("Amber", model.AnswerDraft);
            var text = Assert.Single(view.GetVisualDescendants().OfType<TextBox>(),
                box => box.IsEffectivelyVisible && box.PlaceholderText == "Your answer");
            text.Text = "  Amber with teal trim.";
            Assert.True(submit.IsEffectivelyEnabled);
            submit.Command!.Execute(submit.CommandParameter);
            await WaitUntilAsync(() => model.QuestionPrompt is null);
            Assert.Equal((question.QuestionId, question.RunRevision, "  Amber with teal trim."), gateway.Received);
            Assert.Equal("A separate message", model.DraftMessage);
        }
        finally { window.Close(); }
    }

    private sealed class RecordingQuestionGateway(AgentPendingQuestion question) : NoOpRunGateway, IAgentQuestionGateway
    {
        public (Guid QuestionId, long Revision, string Answer)? Received { get; private set; }
        public AgentPendingQuestion? GetPendingQuestion(Guid sessionId)
            => sessionId == question.SessionId && Received is null ? question : null;
        public Task AnswerQuestionAsync(AgentPendingQuestion displayed, string answer, CancellationToken token)
        {
            Received = (displayed.QuestionId, displayed.RunRevision, answer);
            return Task.CompletedTask;
        }
    }

    [AvaloniaFact]
    public async Task SessionActionsStopTargetsTheClickedSessionBetweenTurns()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profiles = services.ProfileService;
        var original = Assert.Single(services.SessionService.ListSessions());
        services.SessionService.CreateSession("Other session", workspaceId: original.WorkspaceId, profileId: original.ProfileId);
        using var view = CreateAgentChatView(scope, services, profiles);
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            await view.OnNavigatedToAsync(new PackageViewNavigationContext("younics.ai.agent.chat", new Dictionary<string, string?>()));
            var model = Assert.IsType<AgentChatViewModel>(view.DataContext);
            var displayed = Assert.IsType<AgentSessionListItemViewModel>(model.SelectedSession);
            var other = Assert.Single(model.Sessions, item => item.SessionId != displayed.SessionId);
            var picker = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>(),
                item => item.Name?.EndsWith("SessionComboBox", StringComparison.Ordinal) == true && item.IsEffectivelyVisible);
            picker.IsDropDownOpen = true;
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            var actions = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => button.DataContext == other && AutomationProperties.GetName(button) == "Session actions");
            actions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            var stop = Assert.Single(window.GetVisualDescendants().OfType<MenuItem>(), item => Equals(item.Header, "Stop session work"));
            Assert.True(stop.IsEffectivelyEnabled);
            Assert.Same(model.StopRunCommand, stop.Command);
            Assert.Same(other, stop.CommandParameter);
            await Assert.IsAssignableFrom<IAsyncRelayCommand>(stop.Command).ExecuteAsync(stop.CommandParameter);
            Assert.Equal("No active run to stop.", other.StatusText);
            Assert.NotEqual(other.StatusText, displayed.StatusText);
            Assert.Same(displayed, model.SelectedSession);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task AgentChatView_TranscriptUsesFullWidthResponsiveGutters()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profileService = services.ProfileService;
        var session = Assert.Single(services.SessionService.ListSessions());
        services.SessionService.AppendTextTurn(
            session.SessionId,
            AgentMessageRole.Assistant,
            "A transcript row that verifies the responsive content surface.");
        using var view = CreateAgentChatView(scope, services, profileService);
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Show();
        await view.OnNavigatedToAsync(new PackageViewNavigationContext(
            "younics.ai.agent.chat",
            new Dictionary<string, string?>()));
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);

        var scrollViewer = view.FindControl<ScrollViewer>("TranscriptScrollViewer")!;
        var content = view.FindControl<Border>("TranscriptScrollContent")!;
        var repeater = view.FindControl<ItemsRepeater>("TranscriptItemsControl")!;
        Assert.False(scrollViewer.BringIntoViewOnFocusChange);
        Assert.Equal(new Thickness(30, 30, 42, 30), content.Padding);
        Assert.DoesNotContain("compact", content.Classes);
        Assert.True(double.IsPositiveInfinity(content.MaxWidth));
        Assert.Equal(HorizontalAlignment.Stretch, content.HorizontalAlignment);
        Assert.Equal(HorizontalAlignment.Stretch, repeater.HorizontalAlignment);
        Assert.Equal(scrollViewer.Viewport.Width, content.Bounds.Width, precision: 3);
        Assert.True(scrollViewer.Extent.Width <= scrollViewer.Viewport.Width + 0.5);

        window.Width = 521;
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
        Assert.DoesNotContain("compact", content.Classes);

        window.Width = 519;
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);

        Assert.Contains("compact", content.Classes);
        Assert.Equal(new Thickness(16, 30, 24, 30), content.Padding);
        Assert.Equal(scrollViewer.Viewport.Width, content.Bounds.Width, precision: 3);
        Assert.True(scrollViewer.Extent.Width <= scrollViewer.Viewport.Width + 0.5);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AgentChatView_TranscriptRealizesOnlyViewportRows()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profileService = services.ProfileService;
        var session = Assert.Single(services.SessionService.ListSessions());
        for (var index = 0; index < 90; index++)
        {
            if (index % 3 == 0)
            {
                var callId = $"call-{index}";
                services.SessionService.AppendToolCallTurn(
                    session.SessionId,
                    AgentMessageRole.Assistant,
                    callId,
                    "test_tool",
                    "{}");
                services.SessionService.AppendToolResultTurn(
                    session.SessionId,
                    callId,
                    "test_tool",
                    "{}",
                    $"Output {index}",
                    "Completed.",
                    null,
                    null,
                    false,
                    false,
                    null,
                    null);
            }
            else
            {
                services.SessionService.AppendTextTurn(
                    session.SessionId,
                    AgentMessageRole.Assistant,
                    $"Response {index}: {new string('x', 400)}");
            }
        }

        using var view = RegressionTestAppViews.ChatView(
            profileService,
            services.WorkspaceService,
            services.SessionService,
            NoOpPermissionGateway.Instance,
            NoOpRunGateway.Instance,
            new AgentChatSelectionStateService(scope.Context),
            new AgentToolPresentationService(),
            new AgentExecutionTargetWarmupService(
                services.WorkspaceService,
                services.TargetService),
            null!,
            new AgentAttachmentService(scope.Context),
            NullPackageNotificationService.Instance);
        var window = new Window { Width = 900, Height = 500, Content = view };
        window.Show();

        await Task.Run(async () => await view.OnNavigatedToAsync(
            new PackageViewNavigationContext(
                "younics.ai.agent.chat",
                new Dictionary<string, string?>())));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);

        var viewModel = Assert.IsType<AgentChatViewModel>(view.DataContext);
        await RevealCompactCallsAsync(view, viewModel.TranscriptItems.OfType<AgentActivityGroupRowViewModel>().ToArray());
        var repeater = view.FindControl<ItemsRepeater>("TranscriptItemsControl")!;
        var transcript = GetTranscriptScrollViewer(view);
        var realizedRows = Enumerable.Range(0, viewModel.Messages.Count)
            .Count(index => repeater.TryGetElement(index) is not null);
        Assert.Equal(viewModel.Messages.Count + 2, viewModel.TranscriptItems.Count);
        Assert.Same(viewModel.RunActivityRow, viewModel.TranscriptItems[^2]);
        Assert.IsType<AgentTranscriptTailSentinelRowViewModel>(viewModel.TranscriptItems[^1]);
        Assert.Contains(viewModel.Messages, row => row is AgentTextTranscriptRowViewModel);
        Assert.Contains(viewModel.Messages, row => row is AgentToolInvocationRowViewModel);
        Assert.InRange(realizedRows, 1, 16);
        Assert.Null(repeater.TryGetElement(0));
        Assert.NotNull(repeater.TryGetElement(viewModel.Messages.Count - 1));
        var activity = Assert.IsAssignableFrom<Control>(
            repeater.TryGetElement(viewModel.TranscriptItems.Count - 2));
        var tail = Assert.IsAssignableFrom<Control>(
            repeater.TryGetElement(viewModel.TranscriptItems.Count - 1));
        Assert.True(activity.IsVisible);
        Assert.False(activity.IsHitTestVisible);
        Assert.False(viewModel.RunActivityRow.IsLayoutVisible);
        var dot = Assert.Single(activity.GetVisualDescendants().OfType<Border>(), border => border.Classes.Contains("activity-pulse-dot"));
        Assert.DoesNotContain("pulsing", dot.Classes);
        viewModel.RunActivityRow.IsVisible = true;
        Assert.Contains("pulsing", dot.Classes);
        viewModel.RunActivityRow.IsVisible = false;
        Assert.DoesNotContain("pulsing", dot.Classes);
        Assert.Equal(1, activity.Bounds.Height, precision: 3);
        Assert.Equal(1, tail.Bounds.Height, precision: 3);
        AssertTranscriptTailGeometry(view, viewModel);
        Assert.Null(GetRepeaterMadeAnchor(repeater));
        await WaitForVisibleMarkdownToSettleAsync(view);

        window.MouseMove(new Point(450, 250), RawInputModifiers.None);
        window.MouseWheel(new Point(450, 250), new Vector(0, 2), RawInputModifiers.None);
        await WaitForPendingCoordinatorOperationsAsync(view, TimeSpan.FromSeconds(10));
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
        var detachedAnchor = Assert.IsAssignableFrom<Control>(transcript.CurrentAnchor);
        var detachedRow = Assert.Single(
            viewModel.TranscriptItems,
            row => ReferenceEquals(row, detachedAnchor.DataContext));
        var detachedAnchorKey = detachedRow.AnchorKey;
        var detachedAnchorIndex = viewModel.TranscriptItems
            .Select((row, index) => (row.AnchorKey, Index: index))
            .Single(item => Equals(item.AnchorKey, detachedAnchorKey))
            .Index;
        Assert.Same(detachedAnchor, repeater.TryGetElement(detachedAnchorIndex));
        Assert.Null(GetRepeaterMadeAnchor(repeater));

        GetTranscriptBehavior(view).GetType()
            .GetMethod(nameof(TranscriptViewBehavior.FollowLatestFromExplicitIntent))!
            .Invoke(GetTranscriptBehavior(view), null);
        await WaitForPendingCoordinatorOperationsAsync(view);
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);

        AssertTranscriptTailGeometry(view, viewModel);
        Assert.NotSame(detachedAnchor, transcript.CurrentAnchor);
        Assert.Null(GetRepeaterMadeAnchor(repeater));
        window.Close();
    }

    [AvaloniaFact]
    public async Task AgentChatView_CollapsedToolDetailsAreAbsentAndDestroyedOnCollapse()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profileService = services.ProfileService;
        var session = Assert.Single(services.SessionService.ListSessions());
        services.SessionService.AppendToolCallTurn(
            session.SessionId,
            AgentMessageRole.Assistant,
            "details-call",
            "test_tool",
            "{}");
        services.SessionService.AppendToolResultTurn(
            session.SessionId,
            "details-call",
            "test_tool",
            "{}",
            "Deferred output",
            "Completed.",
            null,
            null,
            false,
            false,
            null,
            null);
        using var view = CreateAgentChatView(scope, services, profileService);
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Show();
        await view.OnNavigatedToAsync(new PackageViewNavigationContext(
            "younics.ai.agent.chat",
            new Dictionary<string, string?>()));
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
        var viewModel = Assert.IsType<AgentChatViewModel>(view.DataContext);
        await RevealCompactCallsAsync(view, viewModel.TranscriptItems.OfType<AgentActivityGroupRowViewModel>().ToArray());
        var toolRow = Assert.Single(viewModel.Messages.OfType<AgentToolInvocationRowViewModel>());
        Assert.False(toolRow.IsExpanded);
        Assert.False(toolRow.HasMaterializedDetails);
        Assert.Empty(FindToolDetailCards(view));
        var portal = Assert.IsAssignableFrom<Panel>(
            view.FindControl<Control>("ToolDetailPreparationPortal"));
        Assert.Empty(portal.GetVisualDescendants().OfType<StreamingMarkdownPresenter>());

        var toolHeader = Assert.Single(
            view.GetVisualDescendants().OfType<Button>(),
            button => button.Classes.Contains("tool-step-header")
                      && ReferenceEquals(button.DataContext, toolRow));
        toolHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => toolRow.IsExpanded);
        await WaitForPendingCoordinatorOperationsAsync(view);
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);

        var detailCard = Assert.Single(FindToolDetailCards(view));
        Assert.True(toolRow.HasMaterializedDetails);

        toolHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => !toolRow.IsExpanded);
        await WaitForPendingCoordinatorOperationsAsync(view);
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);

        Assert.False(toolRow.HasMaterializedDetails);
        Assert.Empty(FindToolDetailCards(view));
        Assert.DoesNotContain(
            view.GetVisualDescendants().OfType<StreamingMarkdownPresenter>(),
            markdown => ReferenceEquals(markdown.DataContext, toolRow));

        toolHeader.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => toolRow.IsExpanded);
        await WaitForPendingCoordinatorOperationsAsync(view);
        Assert.NotSame(detailCard, Assert.Single(FindToolDetailCards(view)));
        window.Close();
    }

    [AvaloniaFact]
    public void TranscriptRowPresenter_ItemsControlHostKeepsManualAnchoring()
    {
        var presenter = new TranscriptRowPresenter
        {
            AnchorKey = "subsession-row",
            Content = new Border { Height = 80 },
        };
        var itemsControl = new ItemsControl();
        itemsControl.Items.Add(presenter);
        var scrollViewer = new ScrollViewer { Content = itemsControl };
        var window = new Window { Width = 300, Height = 200, Content = scrollViewer };

        window.Show();

        Assert.True(GetPrivateBoolean(presenter, "_isManuallyRegistered"));
        window.Close();
    }

    private static async Task WaitForVisibleMarkdownToSettleAsync(Control root)
    {
        for (var pass = 0; pass < 100; pass++)
        {
            await Dispatcher.UIThread.InvokeAsync(
                () => (TopLevel.GetTopLevel(root) as Window)?.UpdateLayout(),
                DispatcherPriority.Render);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            var pending = root.GetVisualDescendants()
                .OfType<Control>()
                .Where(control => control.GetType().Name == nameof(StreamingMarkdownPresenter)
                                  && control.IsEffectivelyVisible)
                .Any(control => Assert.IsType<bool>(control.GetType().GetProperty(
                        "IsRenderPending",
                        System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)));
            if (!pending)
            {
                return;
            }
        }

        Assert.Fail("Visible Markdown did not settle before the tool expansion trace began.");
    }

    private static object? GetRepeaterMadeAnchor(ItemsRepeater repeater)
    {
        var viewportManager = typeof(ItemsRepeater)
            .GetField(
                "_viewportManager",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(repeater)!;
        return viewportManager.GetType()
            .GetField(
                "_makeAnchorElement",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(viewportManager);
    }
}
