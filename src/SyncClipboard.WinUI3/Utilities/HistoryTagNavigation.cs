using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SyncClipboard.Core.ViewModels;
using System.Collections.Generic;

namespace SyncClipboard.WinUI3.Utilities;

internal sealed class HistoryTagNavigation
{
    private readonly HistoryTagLayout layout = new();
    private readonly List<FrameworkElement> visibleItems = [];
    internal IReadOnlyList<FrameworkElement> VisibleItems => visibleItems;

    internal (bool CanExpand, double MaxHeight) KeepSelectionVisible(ItemsControl items, ScrollViewer scroll, bool expanded = false)
    {
        ReadLayout(items, scroll);
        var size = layout.Measure(expanded);
        SetOffset(scroll, layout.KeepSelectionVisible());
        return size;
    }

    internal void ScrollByWheel(ItemsControl items, ScrollViewer scroll, double delta) =>
        SetOffset(scroll, ReadLayout(items, scroll).ScrollByWheel(delta));

    internal void SnapToRow(ItemsControl items, ScrollViewer scroll) =>
        SetOffset(scroll, ReadLayout(items, scroll).SnapToRow());

    internal void Navigate(ItemsControl items, ScrollViewer scroll, HistoryViewModel model, bool forward, bool vertical = false) =>
        SetOffset(scroll, model.NavigateTag(ReadLayout(items, scroll), forward, vertical));

    private static void SetOffset(ScrollViewer scroll, double? offset)
    {
        if (offset is { } y)
            scroll.ChangeView(null, y, null, disableAnimation: true);
    }

    private HistoryTagLayout ReadLayout(ItemsControl items, ScrollViewer scroll)
    {
        var top = scroll.VerticalOffset;
        var bottom = top + scroll.ViewportHeight;
        visibleItems.Clear();
        layout.Begin(top, scroll.ViewportWidth, scroll.ViewportHeight, scroll.ScrollableHeight);
        foreach (var child in GetCandidates(items))
        {
            var bounds = LayoutInformation.GetLayoutSlot(child);
            if (bounds.Bottom > top && bounds.Top < bottom)
                visibleItems.Add(child);
            layout.Add((HistoryTagFilter)child.DataContext, bounds.X, bounds.Y, bounds.Width, bounds.Bottom);
        }
        return layout;
    }

    internal static IEnumerable<FrameworkElement> GetCandidates(ItemsControl items)
    {
        if (items.ItemsPanelRoot is not { } panel)
            yield break;
        foreach (var child in panel.Children)
        {
            if (child is FrameworkElement { Visibility: Visibility.Visible, DataContext: HistoryTagFilter } element
                && LayoutInformation.GetLayoutSlot(element).Height > 0)
                yield return element;
        }
    }
}
