using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.PackageViews;

public partial class AgentChatView
{
    private MenuFlyout? _agentPicker;

    private void OnAgentPickerClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not DropDownButton button || ViewModel is not { HasWorkspaceAgents: true } model) return;
        _agentPicker?.Hide();
        var workspace = model.SelectedWorkspace?.WorkspaceId;
        var selected = model.SelectedProfile?.ProfileId;
        var choices = model.Profiles.ToArray();
        if (choices.Any(p => !WorkspaceProfileId.Allows(p.ProfileId, workspace))) return;
        var template = (IDataTemplate)Resources["AgentDropDownItemTemplate"]!;
        var menu = new MenuFlyout();
        AddGroup("Workspace", true);
        AddGroup("Global", false);
        model.PropertyChanged += CloseIfChanged;
        menu.Closed += (_, _) =>
        {
            model.PropertyChanged -= CloseIfChanged;
            if (_agentPicker == menu) _agentPicker = null;
        };
        _agentPicker = menu;
        menu.ShowAt(button);

        void CloseIfChanged(object? sender, PropertyChangedEventArgs args)
        {
            // An ordinary snapshot refresh can replace records without changing the menu.
            if (args.PropertyName == nameof(model.IsComposerExpanded) || workspace != model.SelectedWorkspace?.WorkspaceId
                || args.PropertyName == nameof(model.HasWorkspaceAgents) && (selected != model.SelectedProfile?.ProfileId
                    || !choices.Select(Key).SequenceEqual(model.Profiles.Select(Key))))
                menu.Hide();
        }

        static (string, string) Key(AgentProfileRecord profile) => (profile.ProfileId, profile.DisplayName);

        void AddGroup(string title, bool local)
        {
            var profiles = choices.Where(p => WorkspaceProfileId.IsScoped(p.ProfileId) == local).ToArray();
            if (profiles.Length == 0) return;
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = new TextBlock { Text = title, Classes = { "agent-scope" } },
                IsEnabled = false, Focusable = false, IsHitTestVisible = false, MinWidth = 210
            });
            foreach (var profile in profiles)
            {
                var item = new MenuItem
                {
                    Header = profile, HeaderTemplate = template, MaxWidth = 320, MinHeight = 32
                };
                if (profile.ProfileId == selected) item.Classes.Add("active-agent");
                AutomationProperties.SetName(item, $"{profile.DisplayName}, {title}");
                item.Click += SelectAgent;
                menu.Items.Add(item);
            }
        }

        void SelectAgent(object? sender, RoutedEventArgs args)
        {
            if (!_disposed && sender is MenuItem { Header: AgentProfileRecord agent } && model.SelectedWorkspace?.WorkspaceId == workspace
                && model.Profiles.FirstOrDefault(p => p.ProfileId == agent.ProfileId) is { } current)
                model.SelectedProfile = current;
        }
    }
}
