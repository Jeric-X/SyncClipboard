using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.WinUI3.Interfaces;
using SyncClipboard.WinUI3.Views;
using SyncClipboard.WinUI3.Win32;
using System;

namespace SyncClipboard.WinUI3.Utilities;

internal sealed class MainWindowHost : IMainWindow, IWindowProvider, IDisposable
{
    private readonly TaskbarIcon _taskbarIcon;
    private readonly ConfigManager _configManager;
    private readonly IThreadDispatcher _dispatcher;
    private readonly Func<MainWindow> _windowFactory;
    private readonly Grid _hostGrid = new();
    private readonly Window _hostWindow;
    private MainWindow? _window;
    private bool _disposed;

    public MainWindowHost(TaskbarIcon taskbarIcon, ConfigManager configManager, IThreadDispatcher dispatcher,
        Func<MainWindow>? windowFactory = null)
    {
        _taskbarIcon = taskbarIcon;
        _configManager = configManager;
        _dispatcher = dispatcher;
        _windowFactory = windowFactory ?? (static () => new MainWindow());

        // 保留消息循环和热键使用的 HWND，始终不激活宿主窗口。
        _hostWindow = new Window { Content = _hostGrid };
        _hostWindow.AppWindow.Hide();
        _configManager.ConfigChanged += OnConfigChanged;
        OnConfigChanged();

        // 等待托盘启动重试成功，避免 Loaded 提前注册图标。
        if (_taskbarIcon.IsCreated)
            _hostGrid.Children.Add(_taskbarIcon);
        else
            _taskbarIcon.TrayIcon.Created += OnTrayIconCreated;
    }

    internal Window HostWindow => _hostWindow;
    public Window? CurrentWindow => _window;

    private void OnTrayIconCreated(object? sender, EventArgs args)
    {
        _taskbarIcon.TrayIcon.Created -= OnTrayIconCreated;
        Dispatch(() => _hostGrid.Children.Add(_taskbarIcon));
    }

    private void OnConfigChanged() =>
        Dispatch(() => _hostWindow.SetTheme(_configManager.GetConfig<ProgramConfig>().Theme));

    private void Dispatch(Action action) => _ = _dispatcher.RunOnMainThreadAsync(() =>
    {
        if (!_disposed)
            action.Invoke();
    });

    Window IWindowProvider.GetOrCreateWindow() => GetOrCreateWindow();

    public MainWindow GetOrCreateWindow()
    {
        if (_window is null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _window = _windowFactory();
            _window.Closed += OnWindowClosed;
        }
        return _window;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (args.Handled || sender is not MainWindow window || !ReferenceEquals(window, _window))
            return;

        window.Closed -= OnWindowClosed;
        _window = null;
    }

    public void Show() => Dispatch(() => GetOrCreateWindow().Show());

    public void OpenPage(PageDefinition page, object? para = null) =>
        Dispatch(() => GetOrCreateWindow().OpenPage(page, para));

    public void NavigateTo(PageDefinition page, NavigationTransitionEffect effect, object? para) =>
        Dispatch(() => _window?.NavigateTo(page, effect, para));

    public void NavigateToLastLevel() => Dispatch(() => _window?.NavigateToLastLevel());

    public void NavigateToNextLevel(PageDefinition page, object? para) =>
        Dispatch(() => _window?.NavigateToNextLevel(page, para));

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _configManager.ConfigChanged -= OnConfigChanged;
        _taskbarIcon.TrayIcon.Created -= OnTrayIconCreated;
        _window?.Destroy();
        _hostGrid.Children.Remove(_taskbarIcon);
        _hostWindow.Close();
    }
}
