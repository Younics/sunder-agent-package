using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;

namespace Sunder.Package.Agent.Subagents.PackageViews;

[Sunder.Sdk.Packaging.SunderPackageView(Sunder.Package.Agent.Subagents.Services.SubagentConstants.SubsessionsViewId, "Subsessions",
    ViewModel = typeof(SubsessionsViewModel), IconPath = "assets/sub-session-icon.png", DefaultPlacement = PackageViewPlacement.LeftTop)]
public partial class SubsessionsView : UserControl,
    IDisposable,
    IPackageViewWarmupTarget,
    IPackageViewNavigationTarget,
    IPackageViewNavigationPreparationTarget
{
    private readonly AdaptiveMasterDetail _adaptiveLayout;
    private readonly TranscriptViewBehavior _transcriptBehavior;
    private PresentationOperationObserver _operations;
    private SubsessionsViewModel? _viewModel;
    private CancellationTokenSource? _navigationCancellation;
    private readonly TranscriptToolExpansion _toolExpansion;
    private int _navigationGeneration;
    private int _anchoredNavigationGeneration;
    private PreparedSubsessionHistoryNavigation? _preparedHistoryNavigation;
    private bool _disposed;

    public SubsessionsView()
    {
        _operations = PresentationOperationObserver.CreateUnreported("Subsessions view");
        InitializeComponent();
        _adaptiveLayout = new AdaptiveMasterDetail(
            this,
            SubsessionAdaptiveLayout,
            SubsessionListPane,
            SubsessionDetailPane,
            isCompact =>
            {
                TranscriptScrollContent.Classes.Set("compact", isCompact);
                if (ViewModel is { } viewModel)
                {
                    viewModel.IsCompactLayout = isCompact;
                }
            });
        _transcriptBehavior = new TranscriptViewBehavior(
            this,
            TranscriptScrollViewer,
            TranscriptItemsControl,
            JumpToLatestTranscriptButton,
            () => ViewModel?.CanLoadOlderTranscriptRows == true,
            (anchor, cancellationToken) => ViewModel?.LoadOlderTranscriptRowsAsync(anchor, cancellationToken)
                                           ?? Task.FromResult(false),
            () => ViewModel?.CanLoadNewerTranscriptRows == true,
            (anchor, cancellationToken) => ViewModel?.LoadNewerTranscriptRowsAsync(
                                                anchor,
                                                cancellationToken,
                                                resumeFollowingWhenCaughtUp: false)
                                            ?? Task.FromResult(false),
            () => ViewModel?.HasNewerTranscriptRows == true,
            () => ViewModel?.IsTranscriptFollowingLatest != false,
            () => ViewModel?.IsTranscriptLoading == true,
            () => ViewModel?.Messages.Count > 0,
            () => ViewModel?.HasSelectedSubsession == true,
            () => ViewModel?.DetachTranscriptFromLatest() == true,
            () => ViewModel?.ResumeTranscriptFollowingLatestIfCaughtUp() == true,
            isVisible => ViewModel?.SetTranscriptJumpToLatestVisible(isVisible),
            anchor => ViewModel?.SetTranscriptViewportAnchor(anchor),
            () => ViewModel?.TranscriptViewportAnchor,
            exception => ViewModel?.ReportTranscriptPagingFailure(exception),
            enumerateRealizedAnchors: () => TranscriptRepeaterAnchors.Enumerate(TranscriptItemsControl, ViewModel?.TranscriptItems),
            realizeAnchorVisual: RealizeTranscriptAnchor,
            realizePreservedAnchorVisual: key => TranscriptRepeaterAnchors.Realize(TranscriptItemsControl, TranscriptAnchorHost,
                ViewModel?.ResolveVisibleTranscriptAnchor(key) ?? key, ViewModel?.TranscriptItems, bringIntoView: false),
            resolvePreservedAnchorKey: key => ViewModel?.ResolveVisibleTranscriptAnchor(key) ?? key,
            realizeTailVisual: () => TranscriptRepeaterAnchors.RealizeTail(TranscriptItemsControl, TranscriptAnchorHost, ViewModel?.TranscriptItems),
            presentationStateChanged: isActive => ViewModel?.SetTranscriptPresentationActive(isActive),
            anchorHost: TranscriptAnchorHost);
        _toolExpansion = new TranscriptToolExpansion(_transcriptBehavior, ToolDetailPreparationPortal,
            () => Resources["SubsessionToolDetailsTemplate"] as IDataTemplate,
            (row, expanded) => ViewModel?.SetTranscriptRowExpanded((SubsessionToolInvocationRowViewModel)row, expanded),
            () => _operations, "subsessions");
    }

    public SubsessionsView(SubsessionsViewModel viewModel)
        : this()
    {
        _viewModel = viewModel;
        _viewModel.PropertyChanging += OnViewModelPropertyChanging;
        _viewModel.TranscriptChanging += OnTranscriptChanging;
        _viewModel.TranscriptChanged += OnTranscriptChanged;
        DataContext = viewModel;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SubsessionsView(
        SubsessionsViewModel viewModel,
        IPackageContext packageContext,
        IPackageNotificationService notifications)
        : this(viewModel)
    {
        _operations.Dispose();
        _operations = new PresentationOperationObserver(
            packageContext,
            notifications,
            "Subsessions view");
    }

    private SubsessionsViewModel? ViewModel => _viewModel ?? DataContext as SubsessionsViewModel;

    internal Control? RealizeTranscriptAnchor(object key)
        => TranscriptRepeaterAnchors.Realize(TranscriptItemsControl, TranscriptAnchorHost,
            ViewModel?.RevealTranscriptAnchor(key) ?? key, ViewModel?.TranscriptItems, bringIntoView: true);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _navigationCancellation?.Cancel();
        _navigationCancellation?.Dispose();
        _navigationCancellation = null;
        _toolExpansion.Dispose();
        _operations.Dispose();
        ToolDetailPreparationPortal.Dispose();
        _adaptiveLayout.Dispose();
        _transcriptBehavior.Dispose();
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanging -= OnViewModelPropertyChanging;
            _viewModel.TranscriptChanging -= OnTranscriptChanging;
            _viewModel.TranscriptChanged -= OnTranscriptChanged;
        }

        DataContext = null;
        _viewModel = null;
    }

    public async ValueTask WarmupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ViewModel is { } viewModel)
        {
            await viewModel.InitializeAsync(cancellationToken);
        }
    }

    public async ValueTask OnNavigatedToAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        if (await PrepareNavigationAsync(context, cancellationToken))
        {
            await OnNavigationPresentedAsync(context, cancellationToken);
        }
    }

    public async ValueTask<bool> PrepareNavigationAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        var current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous = Interlocked.Exchange(ref _navigationCancellation, current);
        var generation = Interlocked.Increment(ref _navigationGeneration);
        previous?.Cancel();
        previous?.Dispose();
        try
        {
            return await OnNavigatedToCoreAsync(context, generation, current.Token);
        }
        finally
        {
            Interlocked.CompareExchange(ref _navigationCancellation, null, current);
            current.Dispose();
        }
    }

    public ValueTask OnNavigationPresentedAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_preparedHistoryNavigation is { } prepared
            && prepared.ViewGeneration == Volatile.Read(ref _navigationGeneration)
            && ViewModel is { } viewModel)
        {
            _preparedHistoryNavigation = null;
            viewModel.AcknowledgeHistoryPresentation(
                prepared.SessionId,
                prepared.AnchorKey,
                cancellationToken);
        }
        return ValueTask.CompletedTask;
    }

    private async Task<bool> OnNavigatedToCoreAsync(
        PackageViewNavigationContext context,
        int generation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != Volatile.Read(ref _navigationGeneration))
        {
            throw new OperationCanceledException("The subsession navigation was superseded.");
        }
        _preparedHistoryNavigation = null;
        _toolExpansion.Reset();
        var anchor = SubsessionsViewModel.TryGetNavigationAnchor(context.Parameters);
        if (anchor is not null)
        {
            Volatile.Write(ref _anchoredNavigationGeneration, generation);
            var preliminaryKey = anchor.AnchorKind == TranscriptNavigationAnchorKind.Text
                ? TranscriptRowAnchorKey.Text(anchor.TurnId)
                : new TranscriptRowAnchorKey($"tool:{anchor.TurnId:N}:{anchor.ItemId:N}");
            _transcriptBehavior.MarkInitialPlacementPending(cancellationToken, preliminaryKey);
        }
        else
        {
            Volatile.Write(ref _anchoredNavigationGeneration, 0);
        }
        if (ViewModel is { } viewModel)
        {
            try
            {
                var prepared = await viewModel.PrepareNavigationAsync(context, cancellationToken);
                if (!prepared)
                {
                    await RestoreRejectedNavigationPresentationAsync(cancellationToken);
                    return false;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != Volatile.Read(ref _navigationGeneration))
                {
                    throw new OperationCanceledException("The subsession navigation was superseded.");
                }
                if (anchor is not null)
                {
                    if (viewModel.NavigationAnchorKey is { } anchorKey)
                    {
                        if (!viewModel.IsCurrentNavigationPlacement(anchor.SessionId))
                        {
                            throw new OperationCanceledException(
                                "The subsession selection superseded transcript placement.");
                        }
                        _transcriptBehavior.SetInitialPlacementAnchor(anchorKey, cancellationToken);
                        _preparedHistoryNavigation = new PreparedSubsessionHistoryNavigation(
                            generation,
                            anchor.SessionId,
                            anchorKey);
                    }
                    else
                    {
                        _transcriptBehavior.MarkInitialPlacementPending(cancellationToken);
                    }
                }
                else
                {
                    _transcriptBehavior.MarkInitialPlacementPending(cancellationToken);
                }
                _transcriptBehavior.OnTranscriptChanged();
                if (anchor is not null
                    || this.IsAttachedToVisualTree() && IsEffectivelyVisible)
                {
                    await _transcriptBehavior.WaitForInitialPresentationAsync(cancellationToken);
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SubsessionHistoryTargetUnavailableException exception)
            {
                viewModel.ReportTranscriptPagingFailure(exception);
                await RestoreRejectedNavigationPresentationAsync(cancellationToken);
                return false;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                viewModel.ReportTranscriptPagingFailure(exception);
                await RestoreRejectedNavigationPresentationAsync(cancellationToken);
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref _anchoredNavigationGeneration, 0, generation);
            }
        }
        return false;
    }

    private async Task RestoreRejectedNavigationPresentationAsync(
        CancellationToken cancellationToken)
    {
        _transcriptBehavior.MarkInitialPlacementPending(cancellationToken);
        _transcriptBehavior.OnTranscriptChanged();
        await _transcriptBehavior.WaitForInitialPresentationAsync(cancellationToken);
    }

    private sealed record PreparedSubsessionHistoryNavigation(
        int ViewGeneration,
        Guid SessionId,
        object AnchorKey);

    private void OnViewModelPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (string.Equals(
                e.PropertyName,
                nameof(SubsessionsViewModel.SelectedSubsession),
                StringComparison.Ordinal)
            && Volatile.Read(ref _anchoredNavigationGeneration) == 0)
        {
            _transcriptBehavior.OnTranscriptSelectionChanging(_navigationCancellation?.Token ?? default);
        }
    }

    private void OnSubsessionItemTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SubsessionListItemViewModel subsession)
        {
            return;
        }

        var viewModel = ViewModel;
        if (viewModel?.SelectedSubsession?.SessionId != subsession.SessionId)
        {
            _transcriptBehavior.MarkInitialPlacementPending();
        }

        viewModel?.ActivateSubsession(subsession);
    }

    private void OnTranscriptChanging(bool isPageApplication)
    {
        // Unrelated live updates do not retire a same-execution detail refresh.
        // The row's identity/revision, navigation and disposal own cancellation.
        _transcriptBehavior.OnTranscriptChanging(isPageApplication);
    }

    private void OnTranscriptChanged() => _transcriptBehavior.OnTranscriptChanged();

    private void TranscriptMarkdown_OnRendered(object? sender, EventArgs e)
        => _transcriptBehavior.OnRenderedContentChanged(sender as ITranscriptGeometrySource);

    private void JumpToLatestTranscript_OnClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

        if (!viewModel.HasNewerTranscriptRows)
        {
            _transcriptBehavior.ScrollToBottom();
        }
        else if (viewModel.JumpToLatestTranscriptCommand.CanExecute(null))
        {
            _transcriptBehavior.JumpToLatest(
                () => viewModel.JumpToLatestTranscriptCommand.Execute(null));
        }
    }

    private void OnActivityGroupHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SubsessionActivityGroupRowViewModel group } header) return;
        e.Handled = true;
        header.Focus();
        var scope = header.GetVisualAncestors().OfType<TranscriptRowPresenter>().FirstOrDefault();
        _transcriptBehavior.MutateViewport(() => group.IsExpanded = !group.IsExpanded,
            TranscriptViewportMutationKind.ToolExpansion, group.AnchorKey, scope, isExpanding: !group.IsExpanded);
    }

    private void OnToolDetailRefreshRequested(object? sender, RoutedEventArgs e) => _toolExpansion.Refresh(sender, e);
    private void OnToolStepHeaderClick(object? sender, RoutedEventArgs e) => _toolExpansion.Toggle(sender, e);
}
