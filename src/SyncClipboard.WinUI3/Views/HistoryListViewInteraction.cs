using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.WinUI3.Utilities;
using System;
using System.Collections.Generic;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace SyncClipboard.WinUI3.Views;

internal sealed class HistoryListViewInteraction : HistoryListInteraction
{
    private readonly ListView list;
    private readonly ILogger logger;
    private readonly PointerEventHandler pressed;
    private readonly PointerEventHandler released;
    private readonly TypedEventHandler<UIElement, ContextRequestedEventArgs> contextRequested;
    private readonly ClickPair rowClicks;
    private readonly ClickPair imageClicks;
    private ListViewItem? pressedItem;

    public HistoryListViewInteraction(ListView list, HistoryViewModel history, ILogger logger,
        TypedEventHandler<UIElement, ContextRequestedEventArgs> contextRequested) : base(history)
    {
        this.list = list;
        this.logger = logger;
        this.contextRequested = contextRequested;
        rowClicks = new(history.HandleItemDoubleClick);
        imageClicks = new(history.HandleImageDoubleClick);
        pressed = Pressed;
        released = Released;
        list.ContainerContentChanging += ContainerChanged;
        AttachSelection();
    }

    public void Detach()
    {
        list.ContainerContentChanging -= ContainerChanged;
        if (list.ItemsPanelRoot is { } panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is ListViewItem item)
                    RemoveHandlers(item);
            }
        }
        list.ClearValue(ListView.SelectedItemProperty);
        DetachSelection();
    }

    protected override IList<object> SelectedItems => list.SelectedItems;
    protected override void Post(Action update) => list.DispatcherQueue.TryEnqueue(() => update());

    protected override void SetMultiSelect(bool enabled)
    {
        list.ClearValue(ListView.SelectedItemProperty);
        HistoryListModeProxy.Current.IsMultiSelecting = enabled;
        list.SelectionMode = enabled ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        if (!enabled)
            list.SetBinding(ListView.SelectedItemProperty, new Binding
            {
                Source = Selection,
                Path = new PropertyPath(nameof(HistorySelectionViewModel.SelectedItem)),
                Mode = BindingMode.TwoWay
            });
    }

    private void ContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (e.ItemContainer is not ListViewItem container)
            return;

        // A recycled container may be rebound to a different row without being destroyed.
        RemoveHandlers(container);
        if (e.InRecycleQueue)
        {
            if (ReferenceEquals(pressedItem, container))
                CancelPointer();
            return;
        }

        container.AddHandler(UIElement.PointerPressedEvent, pressed, true);
        container.AddHandler(UIElement.PointerReleasedEvent, released, true);
        container.AddHandler(UIElement.PointerExitedEvent, released, true);
        container.AddHandler(UIElement.ContextRequestedEvent, contextRequested, true);
        if (Selection.IsMultiSelecting && e.Item is HistoryRecordVM row)
            container.IsSelected = row.IsSelected;
    }

    private void RemoveHandlers(ListViewItem container)
    {
        container.RemoveHandler(UIElement.PointerPressedEvent, pressed);
        container.RemoveHandler(UIElement.PointerReleasedEvent, released);
        container.RemoveHandler(UIElement.PointerExitedEvent, released);
        container.RemoveHandler(UIElement.ContextRequestedEvent, contextRequested);
    }

    private void Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ListViewItem { Content: HistoryRecordVM row } item || e.OriginalSource is not DependencyObject source)
            return;

        var mouse = e.Pointer.PointerDeviceType == PointerDeviceType.Mouse;
        var buttons = mouse ? e.GetCurrentPoint(item).Properties : null;
        var primary = buttons?.IsLeftButtonPressed ?? true;
        var right = buttons?.IsRightButtonPressed == true;
        var (interactive, dragSource) = HitTest(source, item);
        if (!right && interactive)
            return;

        CancelPointer();
        e.Handled = PressRow(row, primary, buttons?.IsMiddleButtonPressed == true, right,
            IsDown(VirtualKey.Control), IsDown(VirtualKey.Shift));
        if (!primary)
            return;

        pressedItem = item;
        if (dragSource is not null)
            dragSource.CanDrag = !e.Handled;

        var clicks = dragSource is Image ? imageClicks : rowClicks;
        clicks.Press(row);
    }

    private static (bool Interactive, FrameworkElement? DragSource) HitTest(DependencyObject source, ListViewItem item)
    {
        FrameworkElement? dragSource = null;
        for (DependencyObject? node = source; node is not null && node != item; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button or CheckBox)
                return (true, null);
            if (node is Image or Grid { Name: "HistoryItemContent" })
                dragSource ??= (FrameworkElement)node;
        }
        return (false, dragSource);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void Released(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, pressedItem))
            CancelPointer();
    }

    public override void CancelPointer()
    {
        pressedItem = null;
        base.CancelPointer();
    }

    public async void StartDrag(UIElement sender, DragStartingEventArgs e)
    {
        CancelPointer();
        if (Selection.IsMultiSelecting || sender is not FrameworkElement { DataContext: HistoryRecordVM row })
        {
            e.Cancel = true;
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            await DragUiHelper.SetDragIconAsync(e.DragUI, row);
            if (!await History.Actions.FillDragPackage(e.Data, row))
                e.Cancel = true;
        }
        catch (Exception ex)
        {
            logger.Write($"Drag operation failed: {ex.Message}");
            e.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private sealed class ClickPair(Action<HistoryRecordVM> doubleClick)
    {
        private HistoryRecordVM? previous;
        private long lastPress;

        public void Press(HistoryRecordVM row)
        {
            var now = Environment.TickCount64;
            var pair = ReferenceEquals(previous, row) && now - lastPress < 300;
            previous = pair ? null : row;
            lastPress = now;
            if (pair)
                doubleClick(row);
        }
    }
}
