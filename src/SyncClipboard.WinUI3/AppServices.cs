using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.WinUI3.ClipboardWinUI;
using SyncClipboard.WinUI3.Interfaces;
using SyncClipboard.WinUI3.Views;
using SyncClipboard.WinUI3.Win32;
using SyncClipboard.WinUI3.Utilities;
using System;

namespace SyncClipboard.WinUI3;

public class AppServices
{
    public static ServiceCollection ConfigureServices(DispatcherQueue dispatcherQueue)
    {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        return ConfigureServices(new ThreadDispatcher(dispatcherQueue));
    }

    public static ServiceCollection ConfigureServices(IThreadDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        var services = new ServiceCollection();

        AppCore.ConfigCommonService(services);
        AppCore.ConfigurateViewModels(services);
        AppCore.ConfigurateUserService(services);

        services.AddTransient<IAppConfig, AppConfig>();
        services.AddSingleton<IPlatformApplication, PlatformApplication>();
        services.AddSingleton(sp => PreviewImageProvider.CreateCache(sp.GetRequiredService<ConfigManager>()));

        services.AddSingleton<IGlobalDialog, Services.WinUIGlobalDialog>();
        services.AddSingleton<IMainWindowDialog>(sp => new Services.WinUIDialog(
            () => (sp.GetRequiredService<IMainWindow>() as IWindowProvider)?.CurrentWindow));
        services.AddSingleton<IHistoryExportDialog, HistoryExportDialogPresenter>();
        services.AddSingleton<IHistoryImportDialog, HistoryImportDialogPresenter>();
        services.AddKeyedSingleton<IMainWindowDialog>(nameof(HistoryWindow), (sp, _) => new Services.WinUIDialog(
            () => (sp.GetRequiredService<IHistoryWindow>() as IWindowProvider)?.CurrentWindow));
        services.AddSingleton<IMainWindow, MainWindowHost>();
        services.AddSingleton<IHistoryWindow, HistoryWindowHost>();
        services.AddSingleton<ClipboardListener>();
        services.AddSingleton<IClipboardChangingListener>(sp => sp.GetRequiredService<ClipboardListener>());
        services.AddSingleton<IClipboardMoniter>(sp => sp.GetRequiredService<ClipboardListener>());
        services.AddSingleton<IClipboardFactory, ClipboardFactory>();
        services.AddSingleton<TaskbarIcon>();
        services.AddSingleton<ITrayIcon, TrayIconImpl>();
        services.AddSingleton<IContextMenu, TrayIconContextMenu>();
        services.AddSingleton<INativeHotkeyRegistry>(sp =>
            new NativeHotkeyRegistry(((MainWindowHost)sp.GetRequiredService<IMainWindow>()).HostWindow));
        services.AddSingleton<ICaretPositionProvider, CaretPositionProvider>();
        services.AddSingleton<INativeWindowController, Win32NativeWindowController>();
        services.AddSingleton<INativeForegroundWindowWatcher, WinEventForegroundWindowWatcher>();
        services.AddSingleton<IMousePositionProvider, MousePositionProvider>();
        services.AddSingleton<IClipboardOwnerProvider, ClipboardOwnerProvider>();
        services.AddTransient<ICurrentSelectedContentProvider, CurrentSelectedContentProvider>();
        services.AddSingleton<IWifiNetworkInfoProvider, WinUIWifiNetworkInfoProvider>();

        services.AddSingleton(dispatcher);

        services.AddTransient<IClipboardSetter<TextProfile>, TextClipboardSetter>();
        services.AddTransient<IClipboardSetter<FileProfile>, FileClipboardSetter>();
        services.AddTransient<IClipboardSetter<ImageProfile>, ImageClipboardSetter>();
        services.AddTransient<IClipboardSetter<GroupProfile>, FileClipboardSetter>();

        return services;
    }
}
