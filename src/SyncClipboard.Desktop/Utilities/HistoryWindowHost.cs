using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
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
    private const uint MaxIdleCloseSeconds = 2_000_000;

    private readonly HistoryViewModel _viewModel;
    private readonly ILogger _logger;
    private readonly ConfigManager? _configManager;
    private readonly Func<HistoryViewModel, ILogger, HistoryWindow> _windowFactory;
    private readonly TimeSpan? _idleCloseDelayOverride;
    private readonly DispatcherTimer _idleCloseTimer;
    private uint _configuredIdleCloseSeconds;
    private HistoryWindow? _window;
    private PixelPoint _savedPosition;
    private bool _hasSavedPosition;
    private double _savedScrollOffsetY;
    private bool _hasSavedScrollOffset;
    private bool _needsRestoreSelectionScroll;
    private IClassicDesktopStyleApplicationLifetime? _shutdownLifetime;

    public HistoryWindowHost(
        HistoryViewModel viewModel,
        ILogger logger,
        ConfigManager? configManager,
        Func<HistoryViewModel, ILogger, HistoryWindow> windowFactory,
        TimeSpan? idleCloseDelay = null)
    {
        _viewModel = viewModel;
        _logger = logger;
        _configManager = configManager;
        _windowFactory = windowFactory;
        _idleCloseDelayOverride = idleCloseDelay;
        _idleCloseTimer = new DispatcherTimer
        {
            Interval = GetIdleCloseDelay() ?? DefaultIdleCloseDelay
        };
        _idleCloseTimer.Tick += OnIdleCloseTimerTick;

        if (_configManager is not null)
        {
            _configuredIdleCloseSeconds = _configManager.GetConfig<PerformanceConfig>().HistoryWindowIdleCloseSeconds;
            _configManager.ConfigChanged += OnConfigChanged;
        }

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
                var restoreScrollOffset = _hasSavedScrollOffset;
                var savedOffsetY = _savedScrollOffsetY;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_window, window) && window.IsVisible && !_viewModel.ScrollToTopOnReopen)
                    {
                        if (!restoreScrollOffset || !window.RestoreScrollOffset(savedOffsetY))
                        {
                            window.ScrollToSelectedItem();
                        }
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

    public void ScrollToTop()
    {
        _hasSavedScrollOffset = false;
        _needsRestoreSelectionScroll = false;
        _window?.ScrollToTop();
    }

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
        if (_window is null || _window.IsVisible || GetIdleCloseDelay() is null)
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
        if (_window.GetScrollViewMetrics(out var offsetY, out _, out _))
        {
            _savedScrollOffsetY = offsetY;
            _hasSavedScrollOffset = true;
        }
        else
        {
            _hasSavedScrollOffset = false;
        }

        _window.AllowClose = true;
        _window.Close();
    }

    private static bool HasActiveDialog(HistoryWindow window) =>
        OverlayLayer.GetOverlayLayer(window)?.GetVisualDescendants()
            .OfType<FAContentDialog>()
            .Any(static dialog => dialog.IsVisible) == true;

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
        _configManager?.ConfigChanged -= OnConfigChanged;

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

    private void OnConfigChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyIdleCloseConfig();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyIdleCloseConfig);
        }
    }

    private void ApplyIdleCloseConfig()
    {
        if (_configManager is null)
        {
            return;
        }

        var seconds = _configManager.GetConfig<PerformanceConfig>().HistoryWindowIdleCloseSeconds;
        if (seconds == _configuredIdleCloseSeconds)
        {
            return;
        }

        _configuredIdleCloseSeconds = seconds;
        if (seconds == 0)
        {
            StopIdleCloseTimer();
            return;
        }

        if (_window is not null && !_window.IsVisible)
        {
            ScheduleIdleClose();
        }
    }

    private TimeSpan? GetIdleCloseDelay()
    {
        if (_configManager is not null)
        {
            var seconds = _configManager.GetConfig<PerformanceConfig>().HistoryWindowIdleCloseSeconds;
            if (seconds == 0)
            {
                return null;
            }

            return _idleCloseDelayOverride ?? TimeSpan.FromSeconds(Math.Min(seconds, MaxIdleCloseSeconds));
        }

        return _idleCloseDelayOverride ?? DefaultIdleCloseDelay;
    }

    private void ScheduleIdleClose()
    {
        _idleCloseTimer.Stop();
        if (GetIdleCloseDelay() is not { } delay)
        {
            return;
        }

        _idleCloseTimer.Interval = delay;
        _idleCloseTimer.Start();
    }

    private void StopIdleCloseTimer()
    {
        _idleCloseTimer.Stop();
    }
}
