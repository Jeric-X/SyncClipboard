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

    private void OnHistoryLayoutUpdated(object? sender, object args)
    {
        if (_disposed || !_HistoryWindowGrid.IsLoaded)
            return;

        if (_TagBar.Visibility == Visibility.Visible)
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
        Add(_captionRects, Bounds(_TitleBar));
        Add(_interactiveRects, Bounds(_SearchArea));
        Add(_interactiveRects, Bounds(_ButtonArea));

        if (!_showingDialog)
        {
            Add(_captionRects, Bounds(_Sidebar));
            Add(_interactiveRects, Bounds(_Transfers));
            Add(_interactiveRects, Bounds(_ManageCategories));

            // A short list leaves draggable space below its last item. A virtualized list fills its viewport.
            var count = _Categories.Items.Count;
            if (count > 0)
            {
                var list = Bounds(_Categories);
                if (_categoryOrderBeforeDrag is null && _Categories.ContainerFromIndex(count - 1) is ListViewItem { ActualHeight: > 0 } last)
                    list.Height = Math.Clamp(Bounds(last).Bottom - list.Top, 0, list.Height);
                Add(_interactiveRects, list);
            }

            if (_TagBar.Visibility == Visibility.Visible)
            {
                Add(_captionRects, Bounds(_TagBar));
                Add(_interactiveRects, Bounds(_TagActions));
                var viewport = Bounds(_TagFilterScroll);
                foreach (var item in _tagNavigation.VisibleItems)
                {
                    var bounds = VisualTreeHelper.GetChildrenCount(item) > 0 &&
                        VisualTreeHelper.GetChild(item, 0) is FrameworkElement button ? Bounds(button) : Bounds(item);
                    bounds.Intersect(viewport);
                    Add(_interactiveRects, bounds);
                }
                if (_TagFilterScroll.ScrollableHeight > 0 && VisualTreeHelper.GetChildrenCount(_TagFilterScroll) > 0 &&
                    VisualTreeHelper.GetChild(_TagFilterScroll, 0) is FrameworkElement template &&
                    template.FindName("VerticalScrollBar") is ScrollBar scrollbar)
                    Add(_interactiveRects, Bounds(scrollbar));
            }
        }

        if (_captionRects.SequenceEqual(_lastCaptionRects) && _interactiveRects.SequenceEqual(_lastInteractiveRects))
            return;

        var source = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _lastCaptionRects = [.. _captionRects];
        _lastInteractiveRects = [.. _interactiveRects];
        source.SetRegionRects(NonClientRegionKind.Caption, _lastCaptionRects);
        source.SetRegionRects(NonClientRegionKind.Passthrough, _lastInteractiveRects);

        void Add(List<RectInt32> regions, Rect bounds)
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
    }

    private Rect Bounds(FrameworkElement element) =>
        element.TransformToVisual(_HistoryWindowGrid).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    // A caption doesn't route XAML wheel or context-menu events to the tag bar.
    private void OnTagBarMessage(object? sender, WindowMessageEventArgs e)
    {
        var message = (WindowMessage)e.Message.MessageId;
        if (message is not (WindowMessage.WM_NCRBUTTONUP or WindowMessage.WM_CONTEXTMENU or WindowMessage.WM_MOUSEWHEEL))
            return;
        if (_showingDialog || !_TagBar.IsLoaded || _TagBar.Visibility != Visibility.Visible)
            return;
        if (message == WindowMessage.WM_CONTEXTMENU && e.Message.LParam == -1)
            return;

        var origin = new System.Drawing.Point();
        if (!User32Interop.ClientToScreen(WinRT.Interop.WindowNative.GetWindowHandle(this), ref origin))
            return;

        var screen = (int)e.Message.LParam;
        var x = (short)screen - origin.X;
        var y = (short)(screen >> 16) - origin.Y;
        var scale = _HistoryWindowGrid.XamlRoot.RasterizationScale;
        var position = new Point(x / scale, y / scale);
        var bar = Bounds(_TagBar);
        if (!bar.Contains(position))
            return;
        foreach (var r in _lastInteractiveRects)
        {
            if (x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height)
                return;
        }

        if (message == WindowMessage.WM_MOUSEWHEEL)
        {
            if (Bounds(_TagFilterScroll).Contains(position))
            {
                _tagNavigation.ScrollByWheel(_TagFilterItems, _TagFilterScroll, (short)(e.Message.WParam >> 16) / 120d);
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        var local = new Point(position.X - bar.X, position.Y - bar.Y);
        _TagBar.ContextFlyout.ShowAt(_TagBar, new FlyoutShowOptions { Position = local });
    }
}
