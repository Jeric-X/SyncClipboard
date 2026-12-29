using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.WinUI3.Utilities;

internal static class HistoryListScrollAnchor
{
    public static void PreserveSelectedItemPosition(ListView list, ScrollViewer? scroll)
    {
        var item = list.SelectedItem;
        if (item is null || scroll is null || list.ContainerFromItem(item) is not FrameworkElement container)
            return;

        var position = container.TransformToVisual(scroll).TransformPoint(new Point());
        var anchor = new HistoryRowPosition(position.Y, container.ActualHeight, scroll.ViewportHeight);
        if (!anchor.IsVisible)
            return;

        list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            EnsureContainerAndRestorePosition(list, scroll, item, anchor));
    }

    private static void EnsureContainerAndRestorePosition(ListView list, ScrollViewer scroll, object item, HistoryRowPosition anchor)
    {
        if (!ReferenceEquals(list.SelectedItem, item) || !list.IsLoaded)
            return;

        list.UpdateLayout();
        if (list.ContainerFromItem(item) is null)
        {
            list.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
            list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => RestorePosition(list, scroll, item, anchor));
        }
        else
        {
            RestorePosition(list, scroll, item, anchor);
        }
    }

    private static void RestorePosition(ListView list, ScrollViewer scroll, object item, HistoryRowPosition anchor)
    {
        if (!ReferenceEquals(list.SelectedItem, item) || !list.IsLoaded)
            return;

        list.UpdateLayout();
        if (list.ContainerFromItem(item) is FrameworkElement current)
        {
            var currentPosition = current.TransformToVisual(scroll).TransformPoint(new Point());
            var y = anchor.RestoreTop(current.ActualHeight, scroll.ViewportHeight);
            scroll.ChangeView(null, scroll.VerticalOffset + currentPosition.Y - y, null, disableAnimation: true);
        }
    }
}
