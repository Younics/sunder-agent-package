using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Runtime;
using Sunder.Sdk.Abstractions;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.PackageViews;

[Sunder.Sdk.Packaging.SunderPackageView(AgentProfilesView.ViewId, "Agents",
    IconPath = "Assets/profile-icon.png", DefaultPlacement = PackageViewPlacement.RightTop)]
public partial class AgentProfilesView : UserControl, IDisposable, IPackageViewWarmupTarget, IPackageViewNavigationTarget
{
    internal const string ViewId = "younics.ai.agent.profiles";
    internal const string ProfileIdParameter = "profileId";
    private readonly AdaptiveMasterDetail _adaptiveLayout;
    private readonly PresentationTaskScope _tasks = new(
        PresentationTaskScope.IgnoreExpectedFailure, PresentationDispatcher.Capture().ShutdownToken);
    private AgentProfilesViewModel? _viewModel;
    private bool _disposed;

    public AgentProfilesView()
    {
        InitializeComponent();
        _adaptiveLayout = new AdaptiveMasterDetail(
            this,
            ProfileAdaptiveLayout,
            ProfileListPane,
            ProfileEditorPane,
            isCompact =>
            {
                var viewModel = _viewModel ?? DataContext as AgentProfilesViewModel;
                if (viewModel is not null)
                {
                    viewModel.IsCompactLayout = isCompact;
                }
            });
    }

    public AgentProfilesView(
        AgentServices.IAgentProfileService profileService,
        IAgentProfileGateway notifications,
        IPackageSettingsNavigationService? settingsNavigationService = null,
        AgentChatSelectionStateService? selection = null)
        : this()
    {
        _viewModel = new AgentProfilesViewModel(profileService, notifications, settingsNavigationService, selection);
        DataContext = _viewModel;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _adaptiveLayout.Dispose();
        _tasks.Dispose();
        _viewModel?.Dispose();
        DataContext = null;
        _viewModel = null;
    }

    public async ValueTask WarmupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((_viewModel ?? DataContext as AgentProfilesViewModel) is { } viewModel)
        {
            await viewModel.InitializeAsync(cancellationToken);
        }
    }

    public async ValueTask OnNavigatedToAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        await WarmupAsync(cancellationToken);
        if ((_viewModel ?? DataContext as AgentProfilesViewModel) is not { } viewModel) return;
        if (!context.Parameters.TryGetValue(ProfileIdParameter, out var id) || string.IsNullOrWhiteSpace(id))
        {
            await viewModel.RefreshWorkspaceAsync(cancellationToken);
            return;
        }
        await viewModel.OpenProfileForSetupAsync(id, cancellationToken);
        await PresentationDispatcher.QueueAsync(() =>
        {
            if (_disposed || viewModel.SelectedProfile?.ProfileId != id) return;
            Control target = ChatModelPicker.IsEffectivelyVisible ? ChatModelPicker
                : ChatProviderSettingsButton.IsEffectivelyVisible ? ChatProviderSettingsButton : ChatProviderPicker;
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded, cancellationToken);
    }

    private void OnProfileItemTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not AgentProfileRecord profile)
        {
            return;
        }

        var viewModel = _viewModel ?? DataContext as AgentProfilesViewModel;
        viewModel?.ActivateProfile(profile);
        if (viewModel?.IsCompactLayout == true)
        {
            FocusProfileDisplayName();
        }
    }

    private void FocusProfileDisplayName()
    {
        _tasks.Run(async cancellationToken =>
        {
            await PresentationDispatcher.QueueAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    ProfileDisplayNameTextBox.Focus();
                }
            }, DispatcherPriority.Background, cancellationToken).ConfigureAwait(false);
        });
    }
}
