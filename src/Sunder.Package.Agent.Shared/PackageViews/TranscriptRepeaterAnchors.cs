using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Sunder.Package.Agent.Shared.PackageViews;

internal static class TranscriptRepeaterAnchors
{
    internal static Control? Realize<TRow>(
        ItemsRepeater repeater, TranscriptScrollAnchorHost host, object key,
        IReadOnlyList<TRow>? items, bool bringIntoView)
    {
        if (items is null) return null;
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index] is ITranscriptAnchorItem anchor && Equals(anchor.AnchorKey, key))
                return RealizeElement(repeater, host, index, anchor, bringIntoView);
        }
        return null;
    }

    internal static Control? RealizeTail<TRow>(
        ItemsRepeater repeater, TranscriptScrollAnchorHost host, IReadOnlyList<TRow>? items)
    {
        if (items is not { Count: > 0 }
            || items[^1] is not ITranscriptAnchorItem { AnchorRole: TranscriptAnchorItemRole.TailSentinel } anchor)
            return null;

        var tail = RealizeElement(repeater, host, items.Count - 1, anchor, bringIntoView: true);
        // A cached tail may already have valid geometry outside the viewport.
        tail?.BringIntoView();
        repeater.UpdateLayout();
        return tail;
    }

    private static Control? RealizeElement(ItemsRepeater repeater, TranscriptScrollAnchorHost host,
        int index, ITranscriptAnchorItem anchor, bool bringIntoView)
    {
        var realized = repeater.TryGetElement(index);
        if (realized is not null && TranscriptRowPresenter.HasLayoutGeometry(realized)) return realized;
        // A focused item may be pinned outside layout. Reintroduce it before
        // GetOrCreateElement can return the pinned control without geometry.
        if (realized is not null)
        {
            using (host.SuspendAnchoring(() => anchor.AnchorKey)) repeater.UpdateLayout();
        }

        if (repeater.GetOrCreateElement(index) is not Control element) return null;
        repeater.UpdateLayout();
        using (bringIntoView ? null : host.SuppressPreservedRealizationNavigation())
            element.BringIntoView();
        repeater.UpdateLayout();
        return repeater.TryGetElement(index) as Control ?? element;
    }

    internal static IEnumerable<(object Item, Control Visual)> Enumerate<TRow>(
        ItemsRepeater repeater, IReadOnlyList<TRow>? items) where TRow : class
    {
        if (items is null) yield break;
        // GetElementIndex reads the child's virtualization metadata. In contrast,
        // TryGetElement searches the children, so calling it for every loaded row
        // multiplies history size by the repeater's realized/recycled pool size.
        foreach (var visual in repeater.GetVisualChildren().OfType<Control>())
        {
            var index = repeater.GetElementIndex(visual);
            if (index >= 0 && index < items.Count
                && ReferenceEquals(items[index], visual.DataContext)
                && visual.DataContext is ITranscriptAnchorItem { AnchorRole: TranscriptAnchorItemRole.Transient } anchor
                && TranscriptRowPresenter.HasLayoutGeometry(visual))
                yield return (anchor.AnchorKey, visual);
        }
    }
}
