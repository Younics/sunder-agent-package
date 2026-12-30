using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Sunder.Package.Agent.Shared.Presentation;

namespace Sunder.Package.Agent.Shared.PackageViews;

internal interface ITranscriptToolRow : ITranscriptToolExpansionOwner, ITranscriptAnchorItem
{
    TranscriptToolDetailState DetailState { get; }
    bool TryMaterializeDetails(TranscriptToolExpansionRequest request, TranscriptToolDetailData? data,
        out TranscriptToolDetailViewModel? details);
}

internal sealed class TranscriptToolExpansion(
    TranscriptViewBehavior behavior,
    TranscriptToolPreparationPortal portal,
    Func<IDataTemplate?> template,
    Action<ITranscriptToolRow, bool> setExpanded,
    Func<PresentationOperationObserver> operations,
    string operationPrefix) : IDisposable
{
    private readonly Dictionary<Control, ITranscriptToolRow> _pendingToolRefreshHeaders = [];
    private CancellationTokenSource? _toolExpansionCancellation;
    private bool _drainingToolRefreshes;
    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        Reset();
    }

    internal void Reset()
    {
        _pendingToolRefreshHeaders.Clear();
        CancelPendingToolExpansion();
    }

    internal void Refresh(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_disposed || sender is not Control { DataContext: ITranscriptToolRow row } source) return;
        var scope = source.GetVisualAncestors().OfType<TranscriptRowPresenter>().FirstOrDefault();
        var header = scope?.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
            button.Classes.Contains("tool-step-header") && ReferenceEquals(button.DataContext, source.DataContext));
        if (header is null) return;
        // Virtualized headers can be reused for a different row before the queue drains.
        _pendingToolRefreshHeaders[header] = row;
        QueueToolDetailRefreshes();
    }

    private void QueueToolDetailRefreshes()
    {
        if (_disposed || _drainingToolRefreshes || _toolExpansionCancellation is not null || _pendingToolRefreshHeaders.Count == 0) return;
        _drainingToolRefreshes = true;
        operations().Submit(new PresentationOperation(operationPrefix + ".refresh-tool-details", "The tool details could not be refreshed."), async _ =>
        {
            try
            {
                while (!_disposed && _toolExpansionCancellation is null && _pendingToolRefreshHeaders.Count > 0)
                {
                    var (header, row) = _pendingToolRefreshHeaders.First();
                    _pendingToolRefreshHeaders.Remove(header);
                    if (header.IsAttachedToVisualTree() && ReferenceEquals(header.DataContext, row)
                        && (row.DetailState.IsExpanded || row.DetailState.FailureText.Length != 0))
                        await ExpandAsync(header, refreshing: true);
                }
            }
            finally
            {
                _drainingToolRefreshes = false;
                QueueToolDetailRefreshes();
            }
        });
    }

    internal void Toggle(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_disposed) return;
        operations().Submit(
            new PresentationOperation(
                operationPrefix + ".expand-tool-details",
                "The tool details could not be opened."),
            _ => ExpandAsync(sender));
    }

    private async Task ExpandAsync(object? sender, bool refreshing = false)
    {
        if (_disposed || sender is not Control header
            || header.DataContext is not ITranscriptToolRow toolRow)
        {
            return;
        }

        var scope = header.GetVisualAncestors()
            .OfType<TranscriptRowPresenter>()
            .FirstOrDefault();
        if (scope is null
            || scope.GetVisualDescendants()
                .OfType<TranscriptToolDetailHost>()
                .FirstOrDefault() is not { } detailHost)
        {
            return;
        }

        var state = toolRow.DetailState;
        if (state.IsExpanded && !refreshing)
        {
            CancelPendingToolExpansion();
            header.Focus();
            if (!TranscriptToolExpansionPreparation.IsCurrent(
                header,
                toolRow,
                scope,
                detailHost,
                toolRow.AnchorKey,
                () => !_disposed && state.IsExpanded))
            {
                return;
            }
            behavior.MutateViewport(
                () =>
                {
                    detailHost.BeginCollapseCompensation();
                    detailHost.Clear(
                        notifyOwner: false,
                        preserveCollapseCompensator: true);
                    state.Collapse();
                    setExpanded(toolRow, false);
                },
                TranscriptViewportMutationKind.ToolExpansion,
                toolRow.AnchorKey,
                scope,
                isExpanding: false);
            return;
        }

        if (state.IsPreparing && !refreshing)
        {
            CancelPendingToolExpansion();
            state.Collapse();
            return;
        }

        CancelPendingToolExpansion();
        var operationCancellation = new CancellationTokenSource();
        var operationToken = operationCancellation.Token;
        _toolExpansionCancellation = operationCancellation;
        var request = state.BeginExpansion();
        if (request is null)
        {
            ReleaseToolExpansionOperation(operationCancellation);
            return;
        }
        var viewportMutationGeneration = behavior.BeginViewportMutationPreparation(
            TranscriptViewportMutationKind.ToolExpansion,
            toolRow.AnchorKey,
            scope,
            isExpanding: true);
        if (viewportMutationGeneration == 0)
        {
            AbandonExpansion();
            ReleaseToolExpansionOperation(operationCancellation);
            return;
        }
        var viewportMutationCommitted = false;

        try
        {
            var detail = await state.LoadAsync(request, operationToken);
            if (!IsCurrent())
            {
                if (state.IsCurrent(request))
                {
                    AbandonExpansion();
                }
                return;
            }
            if (!toolRow.TryMaterializeDetails(request, detail, out var details)
                || details is null)
            {
                state.Fail(request, new InvalidOperationException("Tool details are no longer available."));
                return;
            }

            var prepared = await portal.PrepareAsync(
                details,
                template() ?? throw new InvalidOperationException("The tool detail template is unavailable."),
                ResolveDetailWidth(detailHost, header),
                operationToken,
                currentWidth: () => ResolveDetailWidth(detailHost, header));
            if (!IsCurrent() || !ReferenceEquals(prepared.Content, details))
            {
                if (state.IsCurrent(request))
                {
                    AbandonExpansion();
                }
                return;
            }

            if (refreshing)
            {
                // Loading retained details can span live rows or manual scrolling.
                // Publish against the current viewport, never the pre-read anchor.
                behavior.CancelViewportMutationPreparation(viewportMutationGeneration);
                viewportMutationGeneration = behavior.BeginViewportMutationPreparation(
                    TranscriptViewportMutationKind.ToolExpansion, toolRow.AnchorKey, scope, isExpanding: true);
            }
            viewportMutationCommitted = behavior.CommitViewportMutationPreparation(
                viewportMutationGeneration,
                () =>
                {
                    if (!IsCurrent()) return;
                    if (!portal.Commit(prepared, detailHost, toolRow)
                        || !state.CommitExpanded(request))
                    {
                        detailHost.Clear(notifyOwner: false);
                        state.Collapse();
                        return;
                    }
                    setExpanded(toolRow, true);
                });
            if (state.IsCurrent(request))
            {
                AbandonExpansion();
            }
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested
                                                  || request.CancellationToken.IsCancellationRequested)
        {
            if (state.IsCurrent(request))
            {
                AbandonExpansion();
            }
        }
        catch (Exception exception) when (
            PresentationExceptionPolicy.IsExpectedOperationFailure(exception))
        {
            if (IsCurrent())
            {
                state.Fail(request, exception);
            }
            else if (state.IsCurrent(request))
            {
                AbandonExpansion();
            }
            throw;
        }
        finally
        {
            if (!viewportMutationCommitted)
            {
                behavior.CancelViewportMutationPreparation(viewportMutationGeneration);
            }
            ReleaseToolExpansionOperation(operationCancellation);
        }

        bool IsCurrent() => TranscriptToolExpansionPreparation.IsCurrent(
            header, toolRow, scope, detailHost, request.AnchorKey,
            () => !_disposed && !operationToken.IsCancellationRequested && state.IsCurrent(request));

        void AbandonExpansion()
        {
            if (refreshing) state.Fail(request, new InvalidOperationException("Refresh was interrupted; retry details."));
            else state.Collapse();
        }
    }

    private static double ResolveDetailWidth(Control detailHost, Control header)
    {
        var width = detailHost.Bounds.Width;
        if (!double.IsFinite(width) || width <= 1)
        {
            width = header.Bounds.Width;
        }
        return Math.Max(1, width);
    }

    private void CancelPendingToolExpansion()
    {
        var cancellation = Interlocked.Exchange(ref _toolExpansionCancellation, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
        portal.CancelPreparation();
    }

    private void ReleaseToolExpansionOperation(CancellationTokenSource operation)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(
                ref _toolExpansionCancellation,
                null,
                operation), operation))
        {
            portal.CancelPreparation();
            operation.Dispose();
            QueueToolDetailRefreshes();
        }
    }
}
