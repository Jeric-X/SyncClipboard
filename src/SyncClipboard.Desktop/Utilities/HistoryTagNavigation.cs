using Avalonia;
using Avalonia.Controls;
using SyncClipboard.Core.ViewModels;
using System;
using System.Collections.Generic;

namespace SyncClipboard.Desktop.Utilities;

internal sealed class HistoryTagNavigation
{
    private readonly HistoryTagLayout layout = new();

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
            scroll.Offset = new Vector(0, y);
    }

    private HistoryTagLayout ReadLayout(ItemsControl items, ScrollViewer scroll)
    {
        var viewport = scroll.Viewport;
        layout.Begin(scroll.Offset.Y, viewport.Width, viewport.Height, Math.Max(0, scroll.Extent.Height - viewport.Height));
        foreach (var child in GetCandidates(items))
        {
            var bounds = child.Bounds;
            layout.Add((HistoryTagFilter)child.DataContext!, bounds.X, bounds.Y, bounds.Width, bounds.Bottom);
        }
        return layout;
    }

    internal static IEnumerable<Control> GetCandidates(ItemsControl items)
    {
        if (items.ItemsPanelRoot is not { } panel)
            yield break;
        foreach (var child in panel.Children)
        {
            if (child.IsVisible && child.Bounds.Height > 0 && child.DataContext is HistoryTagFilter)
                yield return child;
        }
    }
}
