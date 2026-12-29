using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.UserServices;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

/// <summary>Window lifecycle, input and composition of the history browser.</summary>
public sealed partial class HistoryViewModel : ObservableObject, IDisposable
{
    private IHistoryWindow window = null!;
    private bool _hasShownWindow;
    private readonly ConfigBase runtimeConfig;
    private readonly ConfigManager _configManager;
    private readonly HistoryManager historyManager;
    private readonly ForegroundWindowTrackingService _foregroundWindowTrackingService;
    private readonly Lazy<IMainWindowDialog> messages;

    public HistoryBrowserViewModel Browser { get; }
    public HistorySelectionViewModel Selection => Browser.Selection;
    public HistoryFiltersViewModel Filters => Browser.Filters;
    public HistoryTransfersViewModel Transfers => Browser.Transfers;
    public HistoryWindowPlacement Placement { get; }
    public HistoryNotifications Notifications { get; }
    public HistoryRecordActions Actions { get; }
    internal HistoryClipboard Clipboard { get; }

    internal HistoryViewModel(HistoryBrowserViewModel browser, HistoryRecordActions actions, HistoryClipboard clipboard,
        HistoryWindowPlacement placement, HistoryNotifications notifications, HistoryManager historyManager,
        ForegroundWindowTrackingService foreground, ConfigManager configManager,
        ConfigBase runtimeConfig, Lazy<IMainWindowDialog> messages)
    {
        Browser = browser;
        Actions = actions;
        Clipboard = clipboard;
        Placement = placement;
        Notifications = notifications;
        this.historyManager = historyManager;
        this.runtimeConfig = runtimeConfig;
        this.messages = messages;
        _configManager = configManager;
        _foregroundWindowTrackingService = foreground;

        Filters.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Filters.SelectedFilter))
                OnPropertyChanged(nameof(ShowImageGallery));
        };
        Selection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Selection.IsMultiSelecting) && Selection.IsMultiSelecting)
                ClearQuickActionHints();
        };
        Selection.ExportOpening += OnPopupOpened;
        Browser.ReloadStarted += ResetNumberedActions;
        Browser.ReloadFinished += RefreshQuickActionHints;
        Browser.RecordRemoved += RemoveRecordShortcut;
    }

    public void Dispose()
    {
        Selection.CancelMultiSelectLongPress();
        Browser.Dispose();
        Transfers.Dispose();
        Notifications.Dispose();
    }

    public Task Init(IHistoryWindow window)
    {
        if (this.window is not null)
            return Task.CompletedTask;

        Attach(window);
        if (!OperatingSystem.IsLinux())
            _foregroundWindowTrackingService.SetHistoryWindow(window.GetNativeWindowInfo());
        return Browser.StartAsync();
    }

    internal void Attach(IHistoryWindow window)
    {
        this.window = window;
        Browser.Attach(window);
        Clipboard.Attach(window, ScrollToTop);
    }

    public HistoryShortcutSettingsViewModel CreateShortcutSettings(IMainWindowDialog messages) =>
        new(_configManager, messages);

    public HistoryDialogs CreateDialogs(IMainWindowDialog messages, Action restoreFocus) =>
        new(this, historyManager, messages, restoreFocus);

    public Task HandleCopyButtonAsync(HistoryRecordVM record, bool paste, Hotkey? shortcut = null) =>
        Clipboard.CopyAsync(record, paste, shortcut);

    public async Task RemoveRecordTagAsync(HistoryPreviewTag tag)
    {
        try
        {
            await Filters.RemoveRecordTagAsync(tag);
        }
        catch (Exception ex)
        {
            Notifications.Show(string.Format(I18n.Strings.OperationFailedRetryMessage, ex.Message));
        }
    }

    public void ViewImage(HistoryRecordVM record)
    {
        if (record.FilePath.Length == 0 || !File.Exists(record.FilePath[0]))
        {
            return;
        }
        _remainWindowForViewDetail = true;
        Sys.OpenWithDefaultApp(record.FilePath[0]);
    }

    [RelayCommand]
    private Task ShowOperationInstructionsAsync()
    {
        var message = HistoryShortcutDescriptions.BuildInstructions(_configManager.GetConfig<HistoryShortcutConfig>());
        return messages.Value.ShowMessageAsync(I18n.Strings.HistoryWindowOperations, message);
    }
}
