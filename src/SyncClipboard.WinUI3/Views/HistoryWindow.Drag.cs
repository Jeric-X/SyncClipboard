using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SyncClipboard.WinUI3.Win32;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Foundation;
using Windows.Graphics;
using WinUIEx.Messaging;
using WindowMessage = Vanara.PInvoke.User32.WindowMessage;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryWindow
{
    private readonly List<RectInt32> _captionRects = [];
    private readonly List<RectInt32> _interactiveRects = [];
    private RectInt32[] _lastCaptionRects = [];
    private RectInt32[] _lastInteractiveRects = [];
    private bool _showingDialog;

    private bool TagBarVisible => !_viewModel.Filters.Categories.IsSettingsOpen && _TagBar.Visibility == Visibility.Visible;

    private void OnHistoryLayoutUpdated(object? sender, object args)
    {
        if (_disposed || !_HistoryWindowGrid.IsLoaded)
            return;

        if (TagBarVisible)
            UpdateTagBarLayout();
        UpdateDragRegions();
    }

    // Let Windows own the entire gesture, including the original press and release.
    private void UpdateDragRegions()
    {
        if (_disposed || !_HistoryWindowGrid.IsLoaded || _TitleBar.ActualWidth <= 0)
            return;

        var scale = _HistoryWindowGrid.XamlRoot.RasterizationScale;
        _captionRects.Clear();
        _interactiveRects.Clear();
        AddRegion(_captionRects, ClientBounds(_TitleBar), scale);
        if (_SearchArea.Visibility == Visibility.Visible)
            AddRegion(_interactiveRects, ClientBounds(_SearchArea), scale);
        AddRegion(_interactiveRects, ClientBounds(_ButtonArea), scale);

        if (!_showingDialog)
        {
            CollectSidebarRegions(scale);
            if (TagBarVisible)
                CollectTagRegions(scale);
        }

        if (_captionRects.SequenceEqual(_lastCaptionRects) && _interactiveRects.SequenceEqual(_lastInteractiveRects))
            return;

        var source = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _lastCaptionRects = [.. _captionRects];
        _lastInteractiveRects = [.. _interactiveRects];
        source.SetRegionRects(NonClientRegionKind.Caption, _lastCaptionRects);
        source.SetRegionRects(NonClientRegionKind.Passthrough, _lastInteractiveRects);
    }

    private void CollectSidebarRegions(double scale)
    {
        AddRegion(_captionRects, ClientBounds(_Sidebar), scale);
        AddRegion(_interactiveRects, ClientBounds(_Transfers), scale);
        AddRegion(_interactiveRects, ClientBounds(_ManageCategories), scale);

        // A short list leaves draggable space below its last item. A virtualized list fills its viewport.
        var count = _Categories.Items.Count;
        if (count > 0)
        {
            var list = ClientBounds(_Categories);
            if (_categoryOrderBeforeDrag is null && _Categories.ContainerFromIndex(count - 1) is ListViewItem { ActualHeight: > 0 } last)
                list.Height = Math.Clamp(ClientBounds(last).Bottom - list.Top, 0, list.Height);
            AddRegion(_interactiveRects, list, scale);
        }
    }

    private void CollectTagRegions(double scale)
    {
        AddRegion(_captionRects, ClientBounds(_TagBar), scale);
        AddRegion(_interactiveRects, ClientBounds(_TagActions), scale);
        var viewport = ClientBounds(_TagFilterScroll);
        foreach (var item in _tagNavigation.VisibleItems)
        {
            var bounds = VisualTreeHelper.GetChildrenCount(item) > 0 &&
                VisualTreeHelper.GetChild(item, 0) is FrameworkElement button ? ClientBounds(button) : ClientBounds(item);
            bounds.Intersect(viewport);
            AddRegion(_interactiveRects, bounds, scale);
        }
        if (_TagFilterScroll.ScrollableHeight > 0 && VisualTreeHelper.GetChildrenCount(_TagFilterScroll) > 0 &&
            VisualTreeHelper.GetChild(_TagFilterScroll, 0) is FrameworkElement template &&
            template.FindName("VerticalScrollBar") is ScrollBar scrollbar)
            AddRegion(_interactiveRects, ClientBounds(scrollbar), scale);
    }

    private static void AddRegion(List<RectInt32> regions, Rect bounds, double scale)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;
        var left = (int)Math.Round(bounds.Left * scale);
        var top = (int)Math.Round(bounds.Top * scale);
        var right = (int)Math.Round(bounds.Right * scale);
        var bottom = (int)Math.Round(bounds.Bottom * scale);
        if (right > left && bottom > top)
            regions.Add(new RectInt32(left, top, right - left, bottom - top));
    }

    private Rect ClientBounds(FrameworkElement element) =>
        element.TransformToVisual(_ScaleHost).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    // A caption doesn't route XAML wheel or context-menu events to the tag bar.
    private void OnTagBarMessage(object? sender, WindowMessageEventArgs e)
    {
        var message = (WindowMessage)e.Message.MessageId;
        if (message is not (WindowMessage.WM_NCRBUTTONUP or WindowMessage.WM_CONTEXTMENU or WindowMessage.WM_MOUSEWHEEL))
            return;
        if (_showingDialog || !_TagBar.IsLoaded || !TagBarVisible)
            return;
        if (message == WindowMessage.WM_CONTEXTMENU && e.Message.LParam == -1)
            return;

        if (TagBarBackgroundPosition((int)e.Message.LParam) is not { } position)
            return;

        if (message == WindowMessage.WM_MOUSEWHEEL)
        {
            if (ClientBounds(_TagFilterScroll).Contains(position))
            {
                _tagNavigation.ScrollByWheel(_TagFilterItems, _TagFilterScroll, (short)(e.Message.WParam >> 16) / 120d);
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        var local = _ScaleHost.TransformToVisual(_TagBar).TransformPoint(position);
        _TagBar.ContextFlyout.ShowAt(_TagBar, new FlyoutShowOptions { Position = local });
    }

    private Point? TagBarBackgroundPosition(int screen)
    {
        var origin = new System.Drawing.Point();
        if (!User32Interop.ClientToScreen(WinRT.Interop.WindowNative.GetWindowHandle(this), ref origin))
            return null;

        var x = (short)screen - origin.X;
        var y = (short)(screen >> 16) - origin.Y;
        var scale = _HistoryWindowGrid.XamlRoot.RasterizationScale;
        var position = new Point(x / scale, y / scale);
        if (!ClientBounds(_TagBar).Contains(position))
            return null;
        foreach (var r in _lastInteractiveRects)
        {
            if (x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height)
                return null;
        }
        return position;
    }
}
