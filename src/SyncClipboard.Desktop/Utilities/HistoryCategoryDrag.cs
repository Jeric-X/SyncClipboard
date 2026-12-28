using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.Desktop.Utilities;

internal sealed class HistoryCategoryDrag
{
    private readonly ListBox list;
    private readonly Border marker;
    private readonly Border label;
    private readonly Action<int, int> move;
    private readonly DispatcherTimer scrollTimer = new() { Interval = TimeSpan.FromMilliseconds(35) };
    private readonly TranslateTransform markerPosition = new();
    private readonly TranslateTransform labelPosition = new();
    private IPointer? pointer;
    private object? category;
    private Point start;
    private Point position;
    private int target;
    private int scrollStep;
    private bool WithinClickDistance => Math.Abs(position.X - start.X) < 5 && Math.Abs(position.Y - start.Y) < 5;

    public HistoryCategoryDrag(ListBox list, Border marker, Border label, Action<int, int> move)
    {
        this.list = list;
        this.marker = marker;
        this.label = label;
        this.move = move;
        marker.RenderTransform = markerPosition;
        label.RenderTransform = labelPosition;
        list.AddHandler(InputElement.PointerPressedEvent, Pressed, RoutingStrategies.Tunnel);
        list.AddHandler(InputElement.PointerMovedEvent, Moved, RoutingStrategies.Tunnel);
        list.AddHandler(InputElement.PointerReleasedEvent, Released, RoutingStrategies.Tunnel);
        list.PointerCaptureLost += (_, e) =>
        {
            if (pointer == e.Pointer)
                Cancel();
        };
        scrollTimer.Tick += (_, _) => Scroll();
    }

    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (pointer is not null || e.Pointer.Type != PointerType.Mouse || !e.GetCurrentPoint(list).Properties.IsLeftButtonPressed
            || e.Source is not Visual visual
            || visual.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not { } option)
            return;
        if (option is HistoryCategoryRow && visual.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;

        // Defer selection until release so reordering does not change the active filter.
        category = option;
        start = e.GetPosition(list);
        pointer = e.Pointer;
        pointer.Capture(list);
        e.Handled = true;
    }

    private void Moved(object? sender, PointerEventArgs e)
    {
        if (pointer != e.Pointer || category is null)
            return;
        e.Handled = true;
        position = e.GetPosition(list);
        if (!label.IsVisible && WithinClickDistance)
            return;

        label.DataContext = category is HistoryCategoryRow row ? row.Option : category;
        label.IsVisible = true;
        UpdateTarget();
    }

    private void UpdateTarget()
    {
        var height = list.Bounds.Height;
        labelPosition.X = category is HistoryCategoryRow ? 30 : list.Bounds.Right;
        labelPosition.Y = Math.Clamp(position.Y - 14, 0, Math.Max(0, height - 28));
        var inside = new Rect(list.Bounds.Size).Contains(position);
        scrollStep = !inside ? 0 : position.Y < 20 ? -10 : position.Y > height - 20 ? 10 : 0;
        scrollTimer.IsEnabled = scrollStep != 0;
        marker.IsVisible = inside && TryPositionMarker(height);
    }

    private bool TryPositionMarker(double height)
    {
        var from = list.Items.IndexOf(category);
        if (from < 0 || ClosestRow() is not { } closest)
            return false;
        var (row, top) = closest;
        var index = list.IndexFromContainer(row);
        var middle = top + row.Bounds.Height / 2;
        // Dropping on the exact midpoint moves the source into the hovered row's slot.
        var after = index > from ? position.Y >= middle : position.Y > middle;
        var edge = after ? top + row.Bounds.Height + row.Margin.Bottom : top - row.Margin.Top;
        var gap = after ? index + 1 : index;
        target = gap > from ? gap - 1 : gap;
        markerPosition.Y = Math.Clamp(edge - 1, 0, Math.Max(0, height - 2));
        return target != from;
    }

    private (Control Row, double Top)? ClosestRow()
    {
        (Control Row, double Top)? closest = null;
        var distance = double.MaxValue;
        foreach (var row in list.GetRealizedContainers())
        {
            if (row.TranslatePoint(default, list) is not { } point)
                continue;
            var middle = point.Y + row.Bounds.Height / 2;
            var delta = Math.Abs(middle - position.Y);
            if (delta >= distance)
                continue;
            distance = delta;
            closest = (row, point.Y);
        }
        return closest;
    }

    private void Scroll()
    {
        if (list.FindDescendantOfType<ScrollViewer>() is not { } scroll)
            return;
        var before = scroll.Offset;
        scroll.Offset = new Vector(before.X, before.Y + scrollStep);
        if (before == scroll.Offset)
        {
            scrollTimer.Stop();
            return;
        }
        list.UpdateLayout();
        UpdateTarget();
    }

    private void Released(object? sender, PointerReleasedEventArgs e)
    {
        if (pointer != e.Pointer || category is null || e.InitialPressMouseButton != MouseButton.Left)
            return;

        e.Handled = true;
        var item = category;
        var from = list.Items.IndexOf(item);
        var dragging = label.IsVisible;
        position = e.GetPosition(list);
        if (dragging)
            UpdateTarget();
        var commit = marker.IsVisible;
        Cancel();
        if (commit)
            move(from, target);
        else if (item is HistoryCategoryOption && !dragging && WithinClickDistance && from >= 0)
            list.SetCurrentValue(ListBox.SelectedItemProperty, item);
    }

    public bool Cancel()
    {
        if (pointer is null)
            return false;
        scrollTimer.Stop();
        marker.IsVisible = label.IsVisible = false;
        label.DataContext = null;
        category = null;
        var captured = pointer;
        pointer = null;
        if (captured.Captured == list)
            captured.Capture(null);
        return true;
    }
}
