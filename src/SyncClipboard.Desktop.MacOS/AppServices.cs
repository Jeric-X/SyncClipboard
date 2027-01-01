using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Desktop.MacOS.Utilities;
using SyncClipboard.Desktop.MacOS.Views;

namespace SyncClipboard.Desktop.MacOS;

public class AppServices
{
    public static ServiceCollection ConfigureServices()
    {
        var services = new ServiceCollection();

        Desktop.AppServices.ConfigDesktopCommonService(services);

        services.AddSingleton<INativeHotkeyRegistry, CarbonHotkeyRegistry>();
        services.AddSingleton<ICaretPositionProvider, CaretPositionProvider>();
        services.AddSingleton<INativeWindowController, MacNativeWindowController>();
        services.AddSingleton<INativeForegroundWindowWatcher, MacForegroundWindowWatcher>();
        services.AddSingleton<IMousePositionProvider, MousePositionProvider>();
        services.AddSingleton<IClipboardOwnerProvider, Utilities.ClipboardOwnerProvider>();
        services.AddSingleton<IMainWindow, MacMainWindowHost>();
        services.AddSingleton<IMainWindowDialog>(sp => new Desktop.Services.AvaloniaDialog(
            () => (sp.GetRequiredService<IMainWindow>() as Desktop.Interfaces.IWindowProvider)?.CurrentWindow));
        services.AddSingleton<IHistoryWindow>(sp => new Desktop.Utilities.HistoryWindowHost(
            sp.GetRequiredService<HistoryViewModel>(),
            sp.GetRequiredService<ILogger>(),
            static (vm, logger) => new HistoryWindow(vm, logger)));
        services.AddSingleton<ITrayIcon, TrayIconImpl>();
        services.AddSingleton<IWifiNetworkInfoProvider, MacWifiNetworkInfoProvider>();
        return services;
    }
}
