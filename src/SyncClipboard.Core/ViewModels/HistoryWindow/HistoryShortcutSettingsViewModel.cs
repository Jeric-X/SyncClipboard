using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities;

namespace SyncClipboard.Core.ViewModels;

public sealed partial class HistoryShortcutSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ConfigManager _configManager;
    private readonly IMainWindowDialog _dialog;
    private HistoryShortcutConfig _current;
    private HistoryShortcutAction _editingAction;

    public HistoryShortcutSettingsViewModel(ConfigManager config, IMainWindowDialog dialog)
    {
        _configManager = config;
        _dialog = dialog;
        _current = config.GetConfig<HistoryShortcutConfig>();
        RefreshShortcuts();
        config.ConfigChanged += OnConfigChanged;
    }

    public void Dispose()
    {
        _configManager.ConfigChanged -= OnConfigChanged;
        ResetHistoryShortcutsCommand.Cancel();
    }

    public IReadOnlyList<HistoryShortcutSetting> ShortcutSettings { get; } = HistoryShortcutConfig.ConfigurableActions
        .Select(action => new HistoryShortcutSetting(action, HistoryShortcutDescriptions.GetActionName(action))).ToArray();

    [ObservableProperty]
    private Hotkey editingShortcut = Hotkey.Nothing;
    partial void OnEditingShortcutChanged(Hotkey value) => ValidateEditingShortcut();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShortcutHasError))]
    [NotifyPropertyChangedFor(nameof(CanSaveShortcut))]
    [NotifyCanExecuteChangedFor(nameof(SaveShortcutCommand))]
    private string shortcutErrorMessage = string.Empty;
    public bool ShortcutHasError => !string.IsNullOrEmpty(ShortcutErrorMessage);
    public bool CanSaveShortcut => !ShortcutHasError;

    private void OnConfigChanged()
    {
        var updated = _configManager.GetConfig<HistoryShortcutConfig>();
        if (updated == _current)
            return;

        _current = updated;
        RefreshShortcuts();
    }

    private void RefreshShortcuts()
    {
        foreach (var setting in ShortcutSettings)
            setting.Hotkey = _current.GetShortcut(setting.Action);
        ValidateEditingShortcut();
    }

    public void BeginEditShortcut(HistoryShortcutSetting setting)
    {
        _editingAction = setting.Action;
        if (EditingShortcut == setting.Hotkey)
            ValidateEditingShortcut();
        else
            EditingShortcut = setting.Hotkey;
    }

    private void ValidateEditingShortcut()
    {
        var (error, conflictingAction) = _current.Validate(_editingAction, EditingShortcut, out var hotkey);
        ShortcutErrorMessage = HistoryShortcutDescriptions.GetErrorMessage(hotkey, error, conflictingAction);
    }

    [RelayCommand(CanExecute = nameof(CanSaveShortcut))]
    private void SaveShortcut()
    {
        ValidateEditingShortcut();
        if (ShortcutHasError)
            return;
        var config = _current;
        var shortcuts = new Dictionary<HistoryShortcutAction, Hotkey>(config.Shortcuts)
        {
            [_editingAction] = EditingShortcut
        };
        _configManager.SetConfig(config with { Shortcuts = shortcuts });
    }

    [RelayCommand]
    private async Task ResetHistoryShortcutsAsync(CancellationToken token)
    {
        if (!await _dialog.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage) || token.IsCancellationRequested)
            return;

        var defaults = new HistoryShortcutConfig();
        foreach (var binding in _current.RecordShortcuts)
        {
            var (error, action) = defaults.ValidateRecordShortcut(binding.Hotkey);
            if (error == HistoryShortcutError.None)
                continue;
            await _dialog.ShowMessageAsync(Strings.ResetToDefault,
                HistoryShortcutDescriptions.GetErrorMessage(binding.Hotkey, error, action));
            return;
        }
        _configManager.SetConfig(_current with { Shortcuts = [] });
    }

    [RelayCommand]
    private async Task ResetShortcutAsync(HistoryShortcutSetting setting)
    {
        var config = _current;
        var defaultHotkey = HistoryShortcutConfig.GetDefault(setting.Action);
        if (config.GetShortcut(setting.Action) == defaultHotkey)
            return;

        var (error, conflictingAction) = config.Validate(setting.Action, defaultHotkey, out var hotkey);
        if (error != HistoryShortcutError.None)
        {
            var conflictingName = conflictingAction.HasValue
                ? HistoryShortcutDescriptions.GetActionName(conflictingAction.Value) : Strings.HistoryRecordPasteBinding;
            var keys = HistoryShortcutDescriptions.Format(hotkey);
            await _dialog.ShowMessageAsync(Strings.ResetToDefault,
                string.Format(Strings.HistoryShortcutResetConflict, keys, conflictingName));
            return;
        }

        var shortcuts = new Dictionary<HistoryShortcutAction, Hotkey>(config.Shortcuts);
        shortcuts.Remove(setting.Action);
        _configManager.SetConfig(config with { Shortcuts = shortcuts });
    }
}

public partial class HistoryShortcutSetting(HistoryShortcutAction action, string name) : ObservableObject
{
    public HistoryShortcutAction Action { get; } = action;
    public string Name { get; } = name;
    public bool IsModified => Hotkey != HistoryShortcutConfig.GetDefault(Action);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModified))]
    private Hotkey hotkey = Hotkey.Nothing;
}
