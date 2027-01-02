using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.WinUI3.Interfaces;
using SyncClipboard.WinUI3.Views;
using SyncClipboard.WinUI3.Win32;
using System;
using System.Collections.Generic;
using Windows.Graphics;

namespace SyncClipboard.WinUI3.Utilities;

internal sealed class HistoryWindowHost : IHistoryWindow, IWindowProvider, IDisposable
{
    private readonly ConfigManager _configManager;
    private readonly HistoryViewModel _viewModel;
    private readonly IThreadDispatcher _dispatcher;
    private readonly Func<HistoryWindow> _windowFactory;
    private readonly DispatcherQueueTimer _idleCloseTimer;
    private readonly TimeSpan? _idleCloseDelayOverride;
    private TimeSpan _idleCloseDelay;
    private HistoryWindow? _window;
    private PointInt32 _savedPosition;
    private bool _hasSavedPosition;
    private double? _savedScrollOffsetY;
    private bool _restoreScrollOnShow;
    private bool _disposed;

    public HistoryWindowHost(ConfigManager configManager, HistoryViewModel viewModel,
        ICaretPositionProvider caretPositionProvider, ILogger logger, IThreadDispatcher dispatcher,
        Func<HistoryWindow>? windowFactory = null, TimeSpan? idleCloseDelayOverride = null)
    {
        _configManager = configManager;
        _viewModel = viewModel;
        _dispatcher = dispatcher;
        _windowFactory = windowFactory ?? (() => new HistoryWindow(configManager, viewModel, caretPositionProvider,
            logger, initializeViewModel: false));
        _idleCloseDelayOverride = idleCloseDelayOverride;
        _idleCloseTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _idleCloseTimer.IsRepeating = false;
        _idleCloseTimer.Tick += OnIdleClose;
        _configManager.ConfigChanged += OnConfigChanged;
        ApplyIdleCloseDelay();
        _ = _viewModel.Init(this);
    }

    public Window? CurrentWindow => _window;
    private IHistoryWindow? History => _window;
    public bool IsVisible => History?.IsVisible ?? false;
    public bool IsActive => History?.IsActive ?? false;
    public bool IsEditingSearch => History?.IsEditingSearch ?? false;
    public int GalleryColumnCount => History?.GalleryColumnCount ?? 1;

    Window IWindowProvider.GetOrCreateWindow() => GetOrCreateWindow();

    public HistoryWindow GetOrCreateWindow()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_window is not null)
            return _window;

        _window = _windowFactory();
        _window.Hidden += ScheduleIdleClose;
        // Placement 可能先于 Show 创建窗口，后续定位应覆盖上次保存的位置。
        if (_hasSavedPosition)
            _window.AppWindow.Move(_savedPosition);
        _restoreScrollOnShow = _hasSavedPosition;
        return _window;
    }

    public void Show(bool activate)
    {
        _idleCloseTimer.Stop();
        var window = GetOrCreateWindow();
        if (_restoreScrollOnShow)
        {
            _restoreScrollOnShow = false;
            if (!_viewModel.ScrollToTopOnReopen)
                window.RequestRestoreScrollOffset(_savedScrollOffsetY);
        }
        window.Show(activate);
    }

    public void Hide() => _window?.Hide();

    public void CenterOnScreen(int width, int height) => GetOrCreateWindow().CenterOnScreen(width, height);

    public bool SetNearCaretPosition(ScreenPosition caretPosition) => GetOrCreateWindow().SetNearCaretPosition(caretPosition);

    public bool SetNearMousePosition(ScreenPosition mousePosition) => GetOrCreateWindow().SetNearMousePosition(mousePosition);

    public bool SetPositionOnScreen(int screenX, int screenY) => GetOrCreateWindow().SetPositionOnScreen(screenX, screenY);

    public void SetTopmost(bool topmost) => _window?.SetTopmost(topmost);

    public NativeWindowInfo? GetNativeWindowInfo() => _window?.GetNativeWindowInfo();

    public void FocusSearch() => _window?.FocusSearch();

    public void ShowTagPicker() => _window?.ShowTagPicker();

    public void ShowTitleEditor() => _window?.ShowTitleEditor();

    public void NavigateTagFilter(bool forward) => _window?.NavigateTagFilter(forward);

    public void NavigateTagFilterVertically(bool down) => _window?.NavigateTagFilterVertically(down);

    public void ToggleTagBarExpanded() => _window?.ToggleTagBarExpanded();

    public IReadOnlyList<HistoryRecordVM> GetVisibleHistoryRecords() => _window?.GetVisibleHistoryRecords() ?? [];

    public void ScrollToTop()
    {
        _savedScrollOffsetY = null;
        _restoreScrollOnShow = false;
        _window?.ScrollToTop();
    }

    public void ScrollToSelectedItem() => _window?.ScrollToSelectedItem();

    public bool GetScrollViewMetrics(out double offsetY, out double viewportHeight, out double extentHeight)
    {
        if (_window is not null)
            return _window.GetScrollViewMetrics(out offsetY, out viewportHeight, out extentHeight);

        offsetY = viewportHeight = extentHeight = 0;
        return false;
    }

    public int? GetPrefetchItemCount(double offsetY, double viewportHeight) =>
        History?.GetPrefetchItemCount(offsetY, viewportHeight);

    private void OnConfigChanged() => _ = _dispatcher.RunOnMainThreadAsync(ApplyIdleCloseDelay);

    private void ApplyIdleCloseDelay()
    {
        if (_disposed)
            return;

        var seconds = _configManager.GetConfig<PerformanceConfig>().HistoryWindowIdleCloseSeconds;
        var delay = seconds == 0
            ? TimeSpan.Zero
            : _idleCloseDelayOverride ?? TimeSpan.FromSeconds(Math.Min(seconds, 2_000_000u));
        if (_idleCloseDelay == delay)
            return;

        _idleCloseDelay = delay;
        _idleCloseTimer.Stop();
        if (_window is not null && !IsVisible)
            ScheduleIdleClose();
    }

    private void ScheduleIdleClose()
    {
        if (_idleCloseDelay <= TimeSpan.Zero || _idleCloseTimer.IsRunning)
            return;

        _idleCloseTimer.Interval = _idleCloseDelay;
        _idleCloseTimer.Start();
    }

    private void OnIdleClose(DispatcherQueueTimer sender, object args)
    {
        _idleCloseTimer.Stop();
        if (_window is null
            || IsVisible
            || _idleCloseDelay <= TimeSpan.Zero
            || _configManager.GetConfig<PerformanceConfig>().HistoryWindowIdleCloseSeconds == 0)
            return;

        if (_viewModel.HasModalOperation || _window.HasActiveDialog())
        {
            ScheduleIdleClose();
            return;
        }

        _savedPosition = _window.AppWindow.Position;
        _hasSavedPosition = true;
        _savedScrollOffsetY = _window.GetScrollViewMetrics(out var offsetY, out _, out _) ? offsetY : null;
        CloseWindow();
    }

    private void CloseWindow()
    {
        if (_window is null)
            return;

        var window = _window;
        _window = null;
        window.Hidden -= ScheduleIdleClose;
        window.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _configManager.ConfigChanged -= OnConfigChanged;
        _idleCloseTimer.Stop();
        _idleCloseTimer.Tick -= OnIdleClose;
        CloseWindow();
    }
}
