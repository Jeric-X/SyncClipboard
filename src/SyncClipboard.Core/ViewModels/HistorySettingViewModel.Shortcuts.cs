using CommunityToolkit.Mvvm.ComponentModel;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public partial class HistorySettingViewModel
{
    public IReadOnlyList<LocaleString<HistoryMouseAction>> MouseActions { get; } = Enum.GetValues<HistoryMouseAction>()
        .Select(action => new LocaleString<HistoryMouseAction>(action, HistoryShortcutDescriptions.GetMouseActionName(action)))
        .ToArray();

    public IReadOnlyList<LocaleString<HistoryQuickAction>> QuickActions { get; } = Enum.GetValues<HistoryQuickAction>()
        .Select(action => new LocaleString<HistoryQuickAction>(action, HistoryShortcutDescriptions.GetQuickActionName(action)))
        .ToArray();

    [ObservableProperty]
    private LocaleString<HistoryQuickAction> quickAction = null!;

    [ObservableProperty]
    private string quickActionDescription = string.Empty;

    partial void OnQuickActionChanged(LocaleString<HistoryQuickAction> value)
    {
        if (!updatingShortcuts && value is not null)
            _configManager.SetConfig(_configManager.GetConfig<HistoryShortcutConfig>() with { QuickAction = value.Key });
    }

    private bool updatingShortcuts;

    [ObservableProperty]
    private LocaleString<HistoryMouseAction> doubleClickAction = null!;
    [ObservableProperty]
    private LocaleString<HistoryMouseAction> middleClickAction = null!;

    partial void OnDoubleClickActionChanged(LocaleString<HistoryMouseAction> value)
    {
        if (!updatingShortcuts && value is not null)
            _configManager.SetConfig(_configManager.GetConfig<HistoryShortcutConfig>() with { DoubleClickAction = value.Key });
    }

    partial void OnMiddleClickActionChanged(LocaleString<HistoryMouseAction> value)
    {
        if (!updatingShortcuts && value is not null)
            _configManager.SetConfig(_configManager.GetConfig<HistoryShortcutConfig>() with { MiddleClickAction = value.Key });
    }

    private void InitializeShortcuts() =>
        _configManager.GetAndListenConfig<HistoryShortcutConfig>(RefreshShortcuts);

    private void RefreshShortcuts(HistoryShortcutConfig config)
    {
        updatingShortcuts = true;
        try
        {
            QuickAction = LocaleString<HistoryQuickAction>.Match(QuickActions, config.QuickAction);
            var prefix = config.GetShortcut(HistoryShortcutAction.QuickActionPrefix);
            QuickActionDescription = prefix == Hotkey.Nothing ? Strings.HistoryQuickActionWithoutPrefixDescription
                : string.Format(Strings.HistoryQuickActionDescription, string.Format(Strings.QuickActionVisibleRecord, QuickAction.ShownString),
                    string.Join("+", HistoryKeycap.FromHotkey(prefix).Select(key => key.Name)));
            DoubleClickAction = LocaleString<HistoryMouseAction>.Match(MouseActions, config.DoubleClickAction);
            MiddleClickAction = LocaleString<HistoryMouseAction>.Match(MouseActions, config.MiddleClickAction);
        }
        finally
        {
            updatingShortcuts = false;
        }
    }
}
