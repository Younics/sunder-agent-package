using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Subagents.Models;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Subagents.PackageViews;

[Sunder.Sdk.Packaging.SunderPackageView(Sunder.Package.Agent.Subagents.Services.SubagentConstants.PackageId + ".profiles", "Subagents",
    ViewModel = typeof(SubagentsViewModel), IconPath = "assets/sub-profile-icon.png", DefaultPlacement = PackageViewPlacement.RightTop)]
public partial class SubagentsView : UserControl, IDisposable, IPackageViewWarmupTarget, IPackageViewNavigationTarget
{
    private readonly AdaptiveMasterDetail _adaptiveLayout;
    private readonly PresentationTaskScope _tasks = new(
        PresentationTaskScope.IgnoreExpectedFailure, PresentationDispatcher.Capture().ShutdownToken);
    private SubagentsViewModel? _viewModel;
    private bool _disposed;

    public SubagentsView()
    {
        InitializeComponent();
        _adaptiveLayout = new AdaptiveMasterDetail(
            this,
            SubagentAdaptiveLayout,
            SubagentListPane,
            SubagentEditorPane,
            isCompact =>
            {
                var viewModel = _viewModel ?? DataContext as SubagentsViewModel;
                if (viewModel is not null)
                {
                    viewModel.IsCompactLayout = isCompact;
                }
            });
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SubagentsView(SubagentsViewModel viewModel)
        : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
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
        DataContext = null;
        _viewModel = null;
    }

    public async ValueTask WarmupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((_viewModel ?? DataContext as SubagentsViewModel) is { } viewModel)
        {
            await viewModel.InitializeAsync(cancellationToken);
        }
    }

    public async ValueTask OnNavigatedToAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        await WarmupAsync(cancellationToken);
        if ((_viewModel ?? DataContext as SubagentsViewModel) is { } model)
            await model.RefreshWorkspaceAsync(cancellationToken);
    }

    private void OnSubagentItemTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SubagentRecord subagent)
        {
            return;
        }

        var viewModel = _viewModel ?? DataContext as SubagentsViewModel;
        viewModel?.ActivateSubagent(subagent);
        if (viewModel?.IsCompactLayout == true)
        {
            FocusSubagentDisplayName();
        }
    }

    private void FocusSubagentDisplayName()
    {
        _tasks.Run(async cancellationToken =>
        {
            await PresentationDispatcher.QueueAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    SubagentDisplayNameTextBox.Focus();
                }
            }, DispatcherPriority.Background, cancellationToken).ConfigureAwait(false);
        });
    }
}
