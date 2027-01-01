using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Desktop.Interfaces;
using SyncClipboard.Desktop.Views;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SyncClipboard.Desktop.Utilities;

internal sealed class HistoryWindowHost : IHistoryWindow, IWindowProvider
{
    public static readonly TimeSpan DefaultIdleCloseDelay = TimeSpan.FromSeconds(60);

    private readonly HistoryViewModel _viewModel;
    private readonly ILogger _logger;
    private readonly Func<HistoryViewModel, ILogger, HistoryWindow> _windowFactory;
    private readonly TimeSpan _idleCloseDelay;
    private readonly DispatcherTimer _idleCloseTimer;
    private HistoryWindow? _window;
    private PixelPoint _savedPosition;
    private bool _hasSavedPosition;
    private bool _needsRestoreSelectionScroll;
    private IClassicDesktopStyleApplicationLifetime? _shutdownLifetime;

    public HistoryWindowHost(
        HistoryViewModel viewModel,
        ILogger logger,
        Func<HistoryViewModel, ILogger, HistoryWindow> windowFactory,
        TimeSpan? idleCloseDelay = null)
    {
        _viewModel = viewModel;
        _logger = logger;
        _windowFactory = windowFactory;
        _idleCloseDelay = idleCloseDelay ?? DefaultIdleCloseDelay;
        _idleCloseTimer = new DispatcherTimer
        {
            Interval = _idleCloseDelay
        };
        _idleCloseTimer.Tick += OnIdleCloseTimerTick;

        _ = _viewModel.Init(this);
    }

    public Window? CurrentWindow => _window;

    public bool IsVisible => _window?.IsVisible ?? false;

    public bool IsActive => _window?.IsActive ?? false;

    public bool IsEditingSearch => (_window as IHistoryWindow)?.IsEditingSearch ?? false;

    public int GalleryColumnCount => (_window as IHistoryWindow)?.GalleryColumnCount ?? 1;

    public Window GetOrCreateWindow()
    {
        EnsureShutdownHook();
        if (_window is not null)
        {
            return _window;
        }

        var window = _windowFactory(_viewModel, _logger);
        window.PropertyChanged += OnWindowPropertyChanged;
        window.Closed += OnWindowClosed;
        _window = window;
        _needsRestoreSelectionScroll = _hasSavedPosition;
        return window;
    }

    public void Show(bool activate)
    {
        StopIdleCloseTimer();
        var wasCreated = _window is null;
        var window = (HistoryWindow)GetOrCreateWindow();
        if (wasCreated && _hasSavedPosition)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = _savedPosition;
        }

        window.Show(activate);
        if (_needsRestoreSelectionScroll)
        {
            _needsRestoreSelectionScroll = false;
            if (!_viewModel.ScrollToTopOnReopen)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_window, window) && window.IsVisible && !_viewModel.ScrollToTopOnReopen)
                    {
                        window.ScrollToSelectedItem();
                    }
                }, DispatcherPriority.Loaded);
            }
        }
    }

    public void Hide()
    {
        _window?.Hide();
        if (_window is not null && !_window.IsVisible)
        {
            ScheduleIdleClose();
        }
    }

    public void CenterOnScreen(int width, int height)
    {
        var window = (HistoryWindow)GetOrCreateWindow();
        window.CenterOnScreen(width, height);
    }

    public void SetTopmost(bool topmost)
    {
        _window?.SetTopmost(topmost);
    }

    public NativeWindowInfo? GetNativeWindowInfo() => _window?.GetNativeWindowInfo();

    public bool SetNearCaretPosition(ScreenPosition caretPosition)
    {
        var window = (HistoryWindow)GetOrCreateWindow();
        return window.SetNearCaretPosition(caretPosition);
    }

    public bool SetNearMousePosition(ScreenPosition mousePosition)
    {
        var window = (HistoryWindow)GetOrCreateWindow();
        return window.SetNearMousePosition(mousePosition);
    }

    public bool SetPositionOnScreen(int screenX, int screenY)
    {
        var window = (HistoryWindow)GetOrCreateWindow();
        return window.SetPositionOnScreen(screenX, screenY);
    }

    public void FocusSearch() => _window?.FocusSearch();

    public void ShowTagPicker() => _window?.ShowTagPicker();

    public void ShowTitleEditor() => _window?.ShowTitleEditor();

    public void NavigateTagFilter(bool forward) => _window?.NavigateTagFilter(forward);

    public void NavigateTagFilterVertically(bool down) => _window?.NavigateTagFilterVertically(down);

    public void ToggleTagBarExpanded() => _window?.ToggleTagBarExpanded();

    public IReadOnlyList<HistoryRecordVM> GetVisibleHistoryRecords() =>
        (_window as IHistoryWindow)?.GetVisibleHistoryRecords() ?? [];

    public void ScrollToTop() => _window?.ScrollToTop();

    public void ScrollToSelectedItem() => _window?.ScrollToSelectedItem();

    public bool GetScrollViewMetrics(out double offsetY, out double viewportHeight, out double extentHeight)
    {
        if (_window is null)
        {
            offsetY = 0;
            viewportHeight = 0;
            extentHeight = 0;
            return false;
        }

        return _window.GetScrollViewMetrics(out offsetY, out viewportHeight, out extentHeight);
    }

    public int? GetPrefetchItemCount(double offsetY, double viewportHeight) =>
        (_window as IHistoryWindow)?.GetPrefetchItemCount(offsetY, viewportHeight);

    private void EnsureShutdownHook()
    {
        if (_shutdownLifetime is not null)
        {
            return;
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _shutdownLifetime = desktop;
            desktop.ShutdownRequested += OnShutdownRequested;
            desktop.Exit += OnApplicationExit;
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _window) || e.Property != Visual.IsVisibleProperty)
        {
            return;
        }

        if (e.NewValue is true)
        {
            StopIdleCloseTimer();
        }
        else
        {
            ScheduleIdleClose();
        }
    }

    private void OnIdleCloseTimerTick(object? sender, EventArgs e)
    {
        StopIdleCloseTimer();
        if (_window is null || _window.IsVisible)
        {
            return;
        }

        if (_viewModel.HasModalOperation || HasActiveDialog(_window))
        {
            ScheduleIdleClose();
            return;
        }

        _savedPosition = _window.Position;
        _hasSavedPosition = true;
        _window.AllowClose = true;
        _window.Close();
    }

    private static bool HasActiveDialog(HistoryWindow window) =>
        OverlayLayer.GetOverlayLayer(window)?.GetVisualDescendants()
            .OfType<FAContentDialog>()
            .Any(static dialog => dialog.IsEffectivelyVisible) == true;

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        StopIdleCloseTimer();
        if (sender is not HistoryWindow closedWindow)
        {
            return;
        }

        closedWindow.PropertyChanged -= OnWindowPropertyChanged;
        closedWindow.Closed -= OnWindowClosed;
        if (ReferenceEquals(_window, closedWindow))
        {
            _window = null;
        }
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        StopIdleCloseTimer();
        if (_window is not null)
        {
            _window.AllowClose = true;
            _window.Close();
        }
    }

    private void OnApplicationExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        StopIdleCloseTimer();
        if (_shutdownLifetime is not null)
        {
            _shutdownLifetime.ShutdownRequested -= OnShutdownRequested;
            _shutdownLifetime.Exit -= OnApplicationExit;
            _shutdownLifetime = null;
        }

        if (_window is not null)
        {
            _window.AllowClose = true;
            _window.Close();
        }
    }

    private void ScheduleIdleClose()
    {
        _idleCloseTimer.Stop();
        _idleCloseTimer.Interval = _idleCloseDelay;
        _idleCloseTimer.Start();
    }

    private void StopIdleCloseTimer()
    {
        _idleCloseTimer.Stop();
    }
}
