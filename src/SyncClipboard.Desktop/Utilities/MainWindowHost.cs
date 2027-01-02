using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Desktop.Interfaces;
using SyncClipboard.Desktop.Views;
using System;

namespace SyncClipboard.Desktop.Utilities;

internal class MainWindowHost(Func<MainWindow> windowFactory)
    : IMainWindow, IWindowProvider, ITopLevelResourceHost
{
    private readonly Func<MainWindow> _windowFactory = windowFactory;
    private MainWindow? _window;
    private Window? _resourceHost;
    private IClassicDesktopStyleApplicationLifetime? _shutdownLifetime;

    public Window? CurrentWindow => _window;

    public IClipboard Clipboard => InvokeOnUIThread(() =>
        GetOrCreateResourceHost().Clipboard
        ?? throw new InvalidOperationException("Main window clipboard is unavailable."));

    public IStorageProvider StorageProvider => InvokeOnUIThread(() =>
        GetOrCreateResourceHost().StorageProvider);

    public Window GetOrCreateWindow() => InvokeOnUIThread(() =>
    {
        EnsureShutdownHook();
        if (_window is not null)
        {
            return _window;
        }

        var window = _windowFactory();
        window.Closed += OnWindowClosed;
        _window = window;
        return window;
    });

    public void Show()
    {
        RunOnUIThread(() => ((IMainWindow)GetOrCreateWindow()).Show());
    }

    public void OpenPage(PageDefinition page, object? para = null)
    {
        RunOnUIThread(() => ((MainWindow)GetOrCreateWindow()).OpenPage(page, para));
    }

    public void NavigateTo(PageDefinition page, NavigationTransitionEffect effect, object? para)
    {
        RunOnUIThread(() => _window?.NavigateTo(page, effect, para));
    }

    public void NavigateToLastLevel()
    {
        RunOnUIThread(() => _window?.NavigateToLastLevel());
    }

    public void NavigateToNextLevel(PageDefinition page, object? para)
    {
        RunOnUIThread(() => _window?.NavigateToNextLevel(page, para));
    }

    protected virtual void OnShutdown()
    {
    }

    private Window GetOrCreateResourceHost()
    {
        EnsureShutdownHook();
        if (_resourceHost is not null)
        {
            return _resourceHost;
        }

        // 用永不显示的最小窗口承载剪贴板与存储服务，避免分配 GPU 渲染目标。
        _resourceHost = new Window
        {
            Width = 1,
            Height = 1
        };
        return _resourceHost;
    }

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

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not MainWindow closedWindow)
        {
            return;
        }

        closedWindow.Closed -= OnWindowClosed;
        if (ReferenceEquals(_window, closedWindow))
        {
            _window = null;
        }
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        // 关闭期间保留 _window 引用，避免页面 NavigatedFrom 访问 App.Current.MainWindow 时重新创建窗口。
        _window?.Close();
    }

    private void OnApplicationExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (_shutdownLifetime is not null)
        {
            _shutdownLifetime.ShutdownRequested -= OnShutdownRequested;
            _shutdownLifetime.Exit -= OnApplicationExit;
            _shutdownLifetime = null;
        }

        OnShutdown();
        _window?.Close();

        var resourceHost = _resourceHost;
        _resourceHost = null;
        resourceHost?.Close();
    }

    private static T InvokeOnUIThread<T>(Func<T> func) =>
        Dispatcher.UIThread.CheckAccess() ? func() : Dispatcher.UIThread.Invoke(func);

    private static void RunOnUIThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.InvokeAsync(action);
        }
    }
}
