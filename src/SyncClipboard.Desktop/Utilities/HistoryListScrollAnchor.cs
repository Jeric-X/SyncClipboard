using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Desktop.Utilities;

internal static class HistoryListScrollAnchor
{
    public static void PreserveSelectedItemPosition(ListBox list)
    {
        var item = list.SelectedItem;
        if (item is null || list.Scroll is not ScrollViewer scroll ||
            list.ContainerFromItem(item) is not Control container ||
            container.TranslatePoint(default, scroll) is not { } position)
        {
            return;
        }

        var anchor = new HistoryRowPosition(position.Y, container.Bounds.Height, scroll.Viewport.Height);
        if (!anchor.IsVisible)
            return;

        Dispatcher.UIThread.Post(() => RestorePosition(list, scroll, item, anchor), DispatcherPriority.Loaded);
    }

    private static void RestorePosition(ListBox list, ScrollViewer scroll, object item, HistoryRowPosition anchor)
    {
        if (!ReferenceEquals(list.SelectedItem, item) || !list.IsAttachedToVisualTree())
            return;

        list.UpdateLayout();
        list.ScrollIntoView(item);
        list.UpdateLayout();
        if (list.ContainerFromItem(item) is Control current &&
            current.TranslatePoint(default, scroll) is { } currentPosition)
        {
            var y = anchor.RestoreTop(current.Bounds.Height, scroll.Viewport.Height);
            scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y + currentPosition.Y - y);
        }
    }
}
