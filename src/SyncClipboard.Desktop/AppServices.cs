using System;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Microsoft.Extensions.DependencyInjection;
using SharpHook;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Desktop.ClipboardAva;
using SyncClipboard.Desktop.ClipboardAva.ClipboardReader;
using SyncClipboard.Desktop.ClipboardAva.ClipboardWriter;
using SyncClipboard.Desktop.ClipboardAva.Fingerprint;
using SyncClipboard.Desktop.Interfaces;
using SyncClipboard.Desktop.Utilities;
using SyncClipboard.Desktop.Utilities.CaretPositionProvider;
using SyncClipboard.Desktop.Utilities.NativeWindowController;
using SyncClipboard.Desktop.Utilities.MousePositionProvider;
using SyncClipboard.Desktop.Views;
using SyncClipboard.Desktop.ViewModels;
using SyncClipboard.Core.Utilities.Network;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Desktop;

public class AppServices
{
    public static void ConfigDesktopCommonService(IServiceCollection services)
    {
        AppCore.ConfigCommonService(services);
        AppCore.ConfigurateViewModels(services);
        services.AddSingleton<DiagnoseViewModel>();
        AppCore.ConfigurateUserService(services);

        services.AddTransient<IAppConfig, AppConfig>();
        services.AddSingleton<IPlatformApplication, PlatformApplication>();
        services.AddSingleton(sp => PreviewImageProvider.CreateCache(sp.GetRequiredService<ConfigManager>()));

        services.AddSingleton<IGlobalDialog, Services.AvaloniaGlobalDialog>();
        services.AddSingleton<IMainWindowDialog>(sp => new Services.AvaloniaDialog(
            () => (sp.GetRequiredService<IMainWindow>() as IWindowProvider)?.CurrentWindow));
        services.AddSingleton<IHistoryExportDialog, HistoryExportDialogPresenter>();
        services.AddSingleton<IHistoryImportDialog, HistoryImportDialogPresenter>();
        services.AddKeyedSingleton<IMainWindowDialog>("HistoryWindow", (sp, key) =>
            new Services.AvaloniaDialog(() =>
            {
                var historyWindow = sp.GetRequiredService<IHistoryWindow>();
                return historyWindow is IWindowProvider provider
                    ? provider.CurrentWindow
                    : historyWindow as Window;
            }));
        services.AddSingleton<IContextMenu, TrayIconContextMenu>();
        services.AddSingleton<IClipboard>(sp =>
        {
            var mainWindow = sp.GetRequiredService<IMainWindow>();
            var clipboard = mainWindow is ITopLevelResourceHost host
                ? host.Clipboard
                : ((Window)mainWindow).Clipboard;
            return clipboard ?? throw new InvalidOperationException("Main window clipboard is unavailable.");
        });
        services.AddSingleton<ClipboardReaderSelector>();
        services.AddSingleton<ClipboardWriterSelector>();
        services.AddSingleton<IClipboardWriteCapabilities>(sp => sp.GetRequiredService<ClipboardWriterSelector>());
        services.AddSingleton<IClipboardWriter, AvaloniaClipboardWriter>();
        services.AddSingleton<IClipboardReader, AvaloniaClipboardReader>();

        // 注册剪贴板指纹提供者
        if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IWifiNetworkInfoProvider, LinuxWifiNetworkInfoProvider>();
            services.AddSingleton<IClipboardFingerprintProvider, LinuxClipboardFingerprintProvider>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IClipboardFingerprintProvider, MacOSClipboardFingerprintProvider>();
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IClipboardFingerprintProvider, WindowsClipboardFingerprintProvider>();
        }

        services.AddSingleton<IClipboardFactory, ClipboardFactory>();
        services.AddSingleton<ClipboardListener>();
        services.AddSingleton<IClipboardChangingListener>(sp => sp.GetRequiredService<ClipboardListener>());
        services.AddSingleton<IClipboardMoniter>(sp => sp.GetRequiredService<ClipboardListener>());
        services.AddTransient<IClipboardSetter<TextProfile>, TextClipboardSetter>();
        services.AddTransient<IClipboardSetter<FileProfile>, FileClipboardSetter>();
        services.AddTransient<IClipboardSetter<ImageProfile>, ImageClipboardSetter>();
        services.AddTransient<IClipboardSetter<GroupProfile>, FileClipboardSetter>();

        services.AddSingleton<IGlobalHook>(_ => new SimpleGlobalHook());

        services.AddTransient<IFontManager, FontManager>();
        services.AddTransient<IThreadDispatcher, ThreadDispatcher>();

        if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IClipboardReader, XClipReader>();
            services.AddSingleton<IClipboardReader, WlClipboardReader>();
            services.AddSingleton<IClipboardWriter, WlClipboardWriter>();
            services.AddSingleton<ICaretPositionProvider, CaretPositionProvider>();
            services.AddSingleton<INativeWindowController, LinuxNativeWindowController>();
            services.AddSingleton<INativeForegroundWindowWatcher, PollingForegroundWindowWatcher>();
            services.AddSingleton<IMousePositionProvider, MousePositionProvider>();
        }

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IWifiNetworkInfoProvider, WindowsWifiNetworkInfoProvider>();
            services.AddSingleton<ICaretPositionProvider, FakeCaretPositionProvider>();
            services.AddSingleton<INativeWindowController, WindowsNativeWindowController>();
            services.AddSingleton<INativeForegroundWindowWatcher, WindowsForegroundWindowWatcher>();
            services.AddSingleton<IMousePositionProvider, FakeMousePositionProvider>();
        }

        if (!OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IMainWindow>(_ => new MainWindowHost(static () => new MainWindow()));
            services.AddSingleton<INativeHotkeyRegistry, SharpHookHotkeyRegistry>();
            services.AddSingleton<IClipboardOwnerProvider, ClipboardOwnerProvider>();
            services.AddSingleton<IHistoryWindow>(sp => new HistoryWindowHost(
                sp.GetRequiredService<HistoryViewModel>(),
                sp.GetRequiredService<ILogger>(),
                sp.GetRequiredService<ConfigManager>(),
                static (vm, logger) => new HistoryWindow(vm, logger)));
        }
    }

    public static ServiceCollection ConfigureServices()
    {
        var services = new ServiceCollection();

        ConfigDesktopCommonService(services);

        return services;
    }
}
