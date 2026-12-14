extern alias BuilderApp;
extern alias McpApp;

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using BuilderApp::Sunder.Package.Agent.Builder;
using McpApp::Sunder.Package.Agent.Mcp;
using McpApp::Sunder.Package.Agent.Mcp.Services;
using Sunder.Sdk.Abstractions;
using SettingsTaskQueueFixture = Sunder.Package.Agent.Tests.SettingsTaskQueueFixture;
using Xunit;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed partial class SettingsLayoutTests
{
    [AvaloniaTheory]
    [InlineData(McpConnectionStatusKind.Connected, "Connected", "Connected, but the server returned no tools.")]
    [InlineData(McpConnectionStatusKind.Error, "Tool discovery failed.", "")]
    public async Task BrowserSignInShowsTheActualDiscoveryOutcome(McpConnectionStatusKind kind, string message, string detail)
    {
        var connected = kind == McpConnectionStatusKind.Connected;
        var gateway = new SettingsLayoutFixtures.McpGateway
        {
            Servers = [new() { ServerId = "remote", Name = "remote", DisplayName = "Remote", OAuthEnabled = true,
                TransportType = ConfiguredMcpTransportType.HttpSse, EndpointUrl = "https://example.com/mcp" }],
            DiscoveryResult = new(new("remote", kind, message, connected ? 1 : 0, ToolCount: connected ? 0 : null), detail, ""),
        };
        var queue = new SettingsTaskQueueFixture();
        using var model = new AgentMcpSettingsViewModel(gateway, new(queue));
        await model.InitializeAsync();
        using var view = new AgentMcpSettingsView(model);
        var window = new Window { Width = 620, Height = 720, Content = view };
        window.Show();
        try
        {
            model.ActivateServer(Assert.Single(model.Servers));
            await model.CurrentDocumentLoad;
            await model.CurrentConnectionStatusLoad;
            await model.AuthorizeMcpServerCommand.ExecuteAsync(null);
            await model.CurrentConnectionStatusLoad;
            window.UpdateLayout();

            Assert.True(model.HasAuthorization);
            Assert.Equal(connected, model.IsConnectionStatusSuccess);
            var rendered = view.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible)
                .Select(block => block.Text).ToArray();
            Assert.Contains(connected ? "Connected" : "Failed", rendered);
            if (connected) Assert.Contains("This server exposes no tools.", rendered);
            var job = Assert.Single(queue.ListTasks());
            Assert.Equal(BackgroundTaskIndicator.Settings, job.Indicator);
            Assert.Equal(connected ? BackgroundTaskState.Completed : BackgroundTaskState.Failed, job.State);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible && Equals(button.Content, "Auth"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(420)]
    [InlineData(1000)]
    public async Task McpToolNamesFollowLiveStatusAndRetainUserCollapse(double width)
    {
        var names = Enumerable.Range(1, 41).Select(i => $"tool_{i:00}").Reverse().ToArray();
        var gateway = new SettingsLayoutFixtures.McpGateway
        {
            Servers = [new() { Name = "many", ServerId = "many", DisplayName = "Many" }],
            DiscoveryResult = new(new("many", McpConnectionStatusKind.Connected, "Connected", 1, names.Length, names), "", ""),
        };
        using var model = new AgentMcpSettingsViewModel(gateway, new(new SettingsTaskQueueFixture()));
        using var view = new AgentMcpSettingsView(model);
        var window = new Window { Content = view, Width = width, Height = 720 };
        window.Show();
        try
        {
            await model.InitializeAsync();
            model.ActivateServer(Assert.Single(model.Servers));
            await model.CurrentDocumentLoad;
            await model.ReconnectMcpServerCommand.ExecuteAsync(null);
            window.UpdateLayout();
            var tools = view.FindControl<Expander>("ConnectedTools")!;
            Assert.True(tools.IsEffectivelyVisible && tools.IsExpanded);
            Assert.Equal("Tools (41)", tools.Header);
            Assert.Equal(names.Reverse(), tools.GetVisualDescendants().OfType<ItemsControl>().Single().Items.Cast<string>());
            tools.IsExpanded = false;
            await model.RefreshCatalogAsync();
            Assert.False(tools.IsExpanded);
            gateway.SetAvailable(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("Unavailable", model.SelectedServer?.Status);
            Assert.Empty(model.ToolNames);
            Assert.False(tools.IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(360)]
    [InlineData(620)]
    [InlineData(1000)]
    public async Task McpImportsBelongToOverviewAndTheirFeedbackRemainsVisible(double width)
    {
        var gateway = new SettingsLayoutFixtures.McpGateway
        {
            Servers = [new() { ServerId = "remote", Name = "remote", DisplayName = "Remote", OAuthEnabled = true,
                TransportType = ConfiguredMcpTransportType.HttpSse, EndpointUrl = "https://example.com/mcp" }]
        };
        var queue = new SettingsTaskQueueFixture();
        using var model = new AgentMcpSettingsViewModel(gateway, new(queue));
        await model.InitializeAsync();
        using var view = new AgentMcpSettingsView(model);
        var window = new Window { Width = width, Height = 720, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            var editor = view.FindControl<Border>("McpEditorPane")!;
            var imports = view.FindControl<Expander>("ImportOptions")!;
            Assert.False(editor.IsEffectivelyVisible);
            Assert.False(imports.IsExpanded);
            Assert.Null(model.SelectedServer);
            imports.IsExpanded = true;
            window.UpdateLayout();
            foreach (var name in new[] { "ImportCommonConfigsButton", "ImportConfigFileButton" })
            {
                var button = view.FindControl<Button>(name)!;
                Assert.True(button.IsEffectivelyVisible);
                Assert.Contains(button.GetVisualAncestors(), control => control.Name == "McpListPane");
                Assert.DoesNotContain(button.GetVisualAncestors(), control => control.Name == "McpEditorPane");
            }
            await model.ImportCommonConfigurationsCommand.ExecuteAsync(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Null(view.FindControl<TextBlock>("McpOperationStatus"));
            Assert.Contains("Imported 2", Assert.Single(queue.ListTasks()).StatusText, StringComparison.Ordinal);
            await model.ImportConfigurationFileAsync("/synthetic/config.json");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Contains(queue.ListTasks(), task => task.StatusText.Contains("Imported 1", StringComparison.Ordinal));
            Assert.Equal(2, Grid.GetRow(imports));
            Assert.Equal(1, gateway.CommonImports);
            Assert.Equal(1, gateway.FileImports);
            Assert.False(model.IsEditorActive);
            model.CreateServerCommand.Execute(null);
            window.UpdateLayout();
            Assert.True(editor.IsEffectivelyVisible);
            Assert.DoesNotContain(editor.GetVisualDescendants().OfType<Button>(), button => button.Content is string text && text.StartsWith("Import", StringComparison.Ordinal));
            Assert.True(IsActionVisible("Local command"));
            Assert.False(view.FindControl<StackPanel>("ConnectionSection")!.IsEffectivelyVisible);
            Assert.False(IsActionVisible("Delete server"));
            var configEditor = view.FindControl<TextEditor>("ConfigEditor")!;
            Assert.Contains("npx", configEditor.Text, StringComparison.Ordinal);
            Assert.Contains(configEditor.TextArea.TextView, configEditor.GetVisualDescendants());
            Assert.Same(Avalonia.Application.Current!.Resources["Sunder.Brush.Accent"], configEditor.TextArea.TextView.LinkTextForegroundBrush);
            UiCapture.Save(window, $"mcp-editor-{width:0}");

            model.BackToServerListCommand.Execute(null);
            view.FindControl<ListBox>("ServerList")!.SelectedItem = Assert.Single(model.Servers);
            await model.CurrentDocumentLoad;
            await model.CurrentConnectionStatusLoad;
            window.UpdateLayout();
            Assert.True(IsActionVisible("Auth"));
            Assert.False(IsActionVisible("Connect"));
            Assert.False(configEditor.IsEffectivelyVisible);
            await model.AuthorizeMcpServerCommand.ExecuteAsync(null);
            Assert.True(gateway.SignedIn);
            Assert.True(IsActionVisible("Reconnect"));
            Assert.True(IsActionVisible("Disconnect"));
            Assert.False(IsActionVisible("Cancel"));
            Assert.Equal("Tools (1)", model.ToolsHeader);
            Assert.True(view.FindControl<Expander>("ConnectedTools")!.IsExpanded);
            Assert.Contains(editor.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "echo");
            UiCapture.Save(window, $"mcp-connected-{width:0}");
            model.BackToServerListCommand.Execute(null);
            Assert.False(editor.IsEffectivelyVisible);

            bool IsActionVisible(string label) => editor.GetVisualDescendants().OfType<Button>()
                .Any(button => button.IsEffectivelyVisible && Equals(button.Content, label));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(360)]
    [InlineData(620)]
    [InlineData(1000)]
    public async Task SkillsOverviewOwnsCommonImportWhileDetailShowsExactlyOneSourceWithoutLosingUrl(double width)
    {
        using var model = new SkillSettingsViewModel(new SettingsLayoutFixtures.SkillGateway());
        await model.InitializeAsync();
        using var view = new SkillSettingsView(model);
        var window = new Window { Width = width, Height = 720, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            var common = view.FindControl<Button>("ImportCommonFoldersButton")!;
            Assert.True(common.IsEffectivelyVisible);
            Assert.Contains(common.GetVisualAncestors(), control => control.Name == "SkillListPane");
            await model.ImportCommonSkillFoldersCommand.ExecuteAsync(null);
            Assert.True(model.IsListActive);
            Assert.True(view.FindControl<TextBlock>("SkillOperationStatus")!.IsEffectivelyVisible);
            model.NewSkillCommand.Execute(null);
            window.UpdateLayout();
            var detail = view.FindControl<Border>("SkillDetailPane")!;
            Assert.DoesNotContain(detail.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Import Common Folders"));
            var github = view.FindControl<StackPanel>("GitHubImportForm")!;
            var local = view.FindControl<StackPanel>("LocalFolderImportForm")!;
            Assert.True(github.IsEffectivelyVisible);
            Assert.False(local.IsEffectivelyVisible);
            model.GithubUrl = "https://github.com/example/skills/tree/main/docs";
            view.FindControl<RadioButton>("LocalFolderSourceButton")!.IsChecked = true;
            Assert.False(model.IsGitHubSource);
            Assert.True(model.IsLocalSource);
            Assert.False(github.IsEffectivelyVisible);
            Assert.True(local.IsEffectivelyVisible);
            view.FindControl<RadioButton>("GitHubSourceButton")!.IsChecked = true;
            Assert.True(github.IsEffectivelyVisible);
            Assert.False(local.IsEffectivelyVisible);
            Assert.Equal("https://github.com/example/skills/tree/main/docs", model.GithubUrl);
            UiCapture.Save(window, $"skills-import-{width:0}");
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(360)]
    [InlineData(620)]
    [InlineData(1000)]
    public async Task MakerUsesCompactCardsWithCollapsedInstallationDetailsAndVisibleDiscoveryAndErrors(double width)
    {
        var backend = new SettingsLayoutFixtures.SdkBackend();
        await using var application = new BuilderProjectApplicationService(backend, null!, null!, null!);
        await using var manager = new BuilderSdkManager(application, new AvaloniaBuilderUiDispatcher());
        var model = new BuilderSettingsViewModel(manager);
        using var view = new BuilderSettingsView(model);
        var window = new Window { Width = width, Height = 720, Content = view };
        window.Show();
        try
        {
            var preparation = model.PrepareNavigationAsync(new("settings:maker", new Dictionary<string, string?>()));
            Assert.True(preparation.IsCompletedSuccessfully);
            Assert.True(await preparation);
            await backend.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            window.UpdateLayout();
            var details = view.GetVisualDescendants().OfType<Expander>().Where(expander => Equals(expander.Header, "Details")).ToArray();
            var sdkActions = view.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("primary-action")).ToArray();
            Assert.Equal(2, details.Length);
            Assert.Equal(2, sdkActions.Length);
            Assert.All(sdkActions, button => Assert.False(button.IsEffectivelyVisible));
            Assert.All(details, expander => Assert.False(expander.IsExpanded));
            Assert.All(model.Cards, card => Assert.Equal("Checking SDKs…", card.Status));
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == ".NET");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "JS");
            backend.Release.TrySetResult();
            await model.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(3));
            window.UpdateLayout();
            Assert.All(sdkActions, button => Assert.False(button.IsEffectivelyVisible));
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<SelectableTextBlock>(), text => text.IsEffectivelyVisible && text.Text!.StartsWith("/synthetic", StringComparison.Ordinal));
            details[0].IsExpanded = true;
            window.UpdateLayout();
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(), text => text.IsEffectivelyVisible && text.Text == "/synthetic/sdk/dotnet");
            Assert.All(view.GetVisualDescendants().OfType<Button>().Where(button => Equals(button.Content, "Repair") || Equals(button.Content, "Remove")), button => Assert.False(button.IsEffectivelyEnabled));
            details[0].IsExpanded = false;
            foreach (var button in sdkActions)
            {
                var card = Assert.IsType<BuilderSdkCardViewModel>(button.DataContext);
                var current = new BuilderToolchainStatus(card.Kind, card.Installations.Select(row => row.Installation).ToArray(),
                    card.RecommendedVersion, DateTimeOffset.UtcNow, false, null);
                card.Apply(current with { Installed = [], UpdateAvailable = true });
                Assert.True(button.IsEffectivelyVisible);
                Assert.Equal("Install SDK", button.Content);
                card.IsRefreshing = true;
                Assert.False(button.IsEffectivelyVisible);
                card.IsRefreshing = false;
                Assert.True(button.IsEffectivelyVisible);
                card.Apply(current with { UpdateAvailable = true });
                Assert.True(button.IsEffectivelyVisible);
                Assert.Equal("Update SDK", button.Content);
                card.Apply(current);
                Assert.False(button.IsEffectivelyVisible);
                card.Apply(current with { UpdateAvailable = null, CatalogError = "Offline" });
                Assert.False(button.IsEffectivelyVisible);
            }
            model.Cards[0].Apply(new(BuilderProjectKind.Dotnet, [], null, null, null, null));
            Assert.True(sdkActions[0].IsEffectivelyVisible);
            model.Cards[0].SetRefreshError("SDK observation unavailable");
            Assert.False(sdkActions[0].IsEffectivelyVisible);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "SDK observation unavailable");
            Assert.Equal(2, backend.Checks);
            UiCapture.Save(window, $"sdk-settings-{width:0}");
        }
        finally { backend.Release.TrySetResult(); window.Close(); }
    }
}
