using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Desktop.Controls;
using SyncClipboard.Desktop.Utilities;
using System;
using System.Collections.Generic;

namespace SyncClipboard.Desktop.Views;

internal sealed class HistoryListBoxInteraction : HistoryListInteraction
{
    private const double DragThreshold = 12;
    private sealed record Press(ListBoxItem Source, HistoryRecordVM Row, PointerPressedEventArgs Event, Point Start);

    private readonly ListBox list;
    private BindingExpressionBase? previewBinding;
    private Press? press;

    public HistoryListBoxInteraction(ListBox list, HistoryViewModel history) : base(history)
    {
        this.list = list;
        list.AddHandler(InputElement.PointerPressedEvent, Pressed, RoutingStrategies.Tunnel);
        list.AddHandler(InputElement.PointerMovedEvent, Moved, RoutingStrategies.Bubble, handledEventsToo: true);
        list.AddHandler(InputElement.PointerReleasedEvent, Released, RoutingStrategies.Bubble, handledEventsToo: true);
        list.ContainerClearing += Clearing;
        list.DoubleTapped += DoubleTapped;
        AttachSelection();
    }

    public void Detach()
    {
        list.RemoveHandler(InputElement.PointerPressedEvent, Pressed);
        list.RemoveHandler(InputElement.PointerMovedEvent, Moved);
        list.RemoveHandler(InputElement.PointerReleasedEvent, Released);
        list.ContainerClearing -= Clearing;
        list.DoubleTapped -= DoubleTapped;
        previewBinding?.Dispose();
        DetachSelection();
    }

    protected override IList<object>? SelectedItems => list.SelectedItems as IList<object>;
    protected override void Post(Action update) => Dispatcher.UIThread.Post(update);

    protected override void SetMultiSelect(bool enabled)
    {
        // Detach first so the mode change cannot clear the preview in the view model.
        previewBinding?.Dispose();
        previewBinding = null;
        list.SelectionMode = enabled ? SelectionMode.Multiple : SelectionMode.Single;
        if (!enabled)
            previewBinding = list.Bind(ListBox.SelectedItemProperty, new Binding(nameof(HistorySelectionViewModel.SelectedItem))
            {
                Source = Selection,
                Mode = BindingMode.TwoWay
            });
    }

    private void DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Selection.SelectedItem is { } row)
            History.HandleItemDoubleClick(row);
    }

    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source || source.FindAncestorOfType<ListBoxItem>(includeSelf: true)
            is not { DataContext: HistoryRecordVM row } item)
            return;

        var (primary, right, middle) = GetPressedButtons(e, item);
        if (!right && IsInteractive(source, item))
            return;

        e.Handled = PressRow(row, primary, right, middle,
            ctrl: e.KeyModifiers.HasFlag(KeyModifiers.Control), shift: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        if (primary && !e.Handled)
            TrackPrimaryPress(item, row, e);
    }

    private void TrackPrimaryPress(ListBoxItem item, HistoryRecordVM row, PointerPressedEventArgs e)
    {
        press = new(item, row, e, e.GetPosition(null));
        // The thumbnail needs its own double-tap. Movement still bubbles through the list.
        if (!OperatingSystem.IsLinux())
            e.Pointer.Capture(e.Source is PreviewImage thumbnail ? thumbnail : item);
    }

    private static (bool Primary, bool Right, bool Middle) GetPressedButtons(PointerPressedEventArgs e, ListBoxItem item)
    {
        if (e.Pointer.Type != PointerType.Mouse)
            return (true, false, false);

        var buttons = e.GetCurrentPoint(item).Properties;
        return (buttons.IsLeftButtonPressed, buttons.IsRightButtonPressed, buttons.IsMiddleButtonPressed);
    }

    private static bool IsInteractive(Visual source, ListBoxItem item)
    {
        for (Visual? node = source; node is not null && node != item; node = node.GetVisualParent())
        {
            if (node is Button or CheckBox)
                return true;
        }
        return false;
    }

    private async void Moved(object? sender, PointerEventArgs e)
    {
        if (press is not { } current || current.Event.Pointer != e.Pointer)
            return;

        var item = current.Source;
        if (e.Pointer.Type == PointerType.Mouse && !new Rect(item.Bounds.Size).Contains(e.GetPosition(item)))
            Selection.CancelMultiSelectLongPress();
        if (OperatingSystem.IsLinux() || Selection.IsMultiSelecting)
            return;

        var delta = e.GetPosition(null) - current.Start;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
            return;

        CancelPointer();
        e.Handled = true;
        await AvaloniaDragDropHelper.DoDragDropAsync(current.Event, data => History.Actions.FillDragPackage(data, current.Row));
    }

    private void Released(object? sender, PointerReleasedEventArgs e)
    {
        if (press?.Event.Pointer == e.Pointer)
            CancelPointer();
    }

    private void Clearing(object? sender, ContainerClearingEventArgs e)
    {
        if (press?.Source == e.Container)
            CancelPointer();
    }

    public override void CancelPointer()
    {
        base.CancelPointer();
        var previous = press;
        press = null;
        if (!OperatingSystem.IsLinux())
            previous?.Event.Pointer.Capture(null);
    }
}
