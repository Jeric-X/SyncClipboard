using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.UserServices;
using SyncClipboard.Core.UserServices.ClipboardService;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Utilities.Keyboard;

namespace SyncClipboard.Core.ViewModels;

internal static class HistoryWindowServices
{
    public static void AddHistoryWindow(this IServiceCollection services)
    {
        services.AddSingleton(CreateHistoryViewModel);
        services.AddSingleton<HistorySettingViewModel>();
    }

    private static HistoryViewModel CreateHistoryViewModel(IServiceProvider services)
    {
        var config = services.GetRequiredService<ConfigManager>();
        var runtime = services.GetRequiredKeyedService<ConfigBase>(Env.RuntimeConfigName);
        var history = services.GetRequiredService<HistoryManager>();
        var logger = services.GetRequiredService<ILogger>();
        var dispatcher = services.GetRequiredService<IThreadDispatcher>();
        var foreground = services.GetRequiredService<ForegroundWindowTrackingService>();
        var setter = services.GetRequiredService<LocalClipboardSetter>();

        // The native window needs this view model before it can host a dialog.
        var messages = new Lazy<IMainWindowDialog>(() => services.GetRequiredKeyedService<IMainWindowDialog>("HistoryWindow"));
        var notifications = new HistoryNotifications();
        var operations = new HistoryOperationRunner(logger);
        var placement = new HistoryWindowPlacement(runtime, services, services.GetRequiredService<ICaretPositionProvider>(),
            services.GetRequiredService<INativeWindowController>(), services.GetRequiredService<IMousePositionProvider>());
        var actions = new HistoryRecordActions(history, services.GetRequiredService<ProfileActionBuilder>(), setter,
            services.GetRequiredService<IProfileEnv>(), services, logger, operations, notifications, config);
        var clipboard = new HistoryClipboard(runtime, actions, setter, services.GetRequiredService<VirtualKeyboard>(),
            foreground, operations, logger, history, notifications);

        var rows = new HistoryRows();
        var filters = new HistoryFiltersViewModel(runtime, history, dispatcher, logger);
        var selection = new HistorySelectionViewModel(filters, history, dispatcher, logger,
            services.GetRequiredService<IHistoryExportDialog>(), messages, operations, rows);
        var transfers = new HistoryTransfersViewModel(runtime, services.GetRequiredService<RemoteClipboardServerFactory>(),
            services.GetRequiredService<HistoryTransferQueue>(), history, dispatcher, operations, notifications, messages);
        var browser = new HistoryBrowserViewModel(filters, selection, transfers, rows, history,
            services.GetRequiredService<HistoryService>(), dispatcher, logger);
        return new HistoryViewModel(browser, actions, clipboard, placement, notifications, history,
            foreground, config, runtime, messages);
    }
}
