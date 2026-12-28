using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public partial class HistoryViewModel
{
    public void NavigateDown()
    {
        if (IsMultiSelecting)
            return;

        var count = HistoryItemCount;
        if (count == 0)
            return;

        var maxIndex = count - 1;
        if (SelectedIndex < maxIndex)
        {
            SelectedIndex++;
        }
        window?.ScrollToSelectedItem();
    }

    public void NavigateUp()
    {
        if (IsMultiSelecting)
            return;

        var count = HistoryItemCount;
        if (count == 0)
            return;

        if (SelectedIndex > 0)
        {
            SelectedIndex--;
        }
        window?.ScrollToSelectedItem();
    }

    public void NavigateToFirst()
    {
        var count = HistoryItemCount;
        if (count == 0)
            return;

        SelectedIndex = 0;
        window?.ScrollToSelectedItem();
    }

    public void NavigateToLast()
    {
        var count = HistoryItemCount;
        if (count == 0)
            return;

        SelectedIndex = count - 1;
        window?.ScrollToSelectedItem();
    }

    public bool HandleKeyPress(
        Key key,
        bool isShiftPressed = false,
        bool isAltPressed = false,
        bool isCtrlPressed = false,
        bool isMetaPressed = false)
        => HandleKeyPress(key, Hotkey.FromModifiers(isShiftPressed, isAltPressed, isCtrlPressed, isMetaPressed));

    private HashSet<Key>? pressedModifiers;

    private bool HasUntrackedModifier(Hotkey modifiers, Key? releasedKey = null) =>
        modifiers.Keys.Any(modifier => modifier != releasedKey && pressedModifiers?.Contains(modifier) != true);

    public void HandleKeyRelease(Key? key, Hotkey modifiers)
    {
        pressedModifiers?.IntersectWith(modifiers.Keys);
        if (key.HasValue)
            pressedModifiers?.Remove(key.Value);
        UpdatePressedModifierHints(HasUntrackedModifier(modifiers, key));
    }

    private void UpdatePressedModifierHints(bool hasUntrackedModifier)
    {
        if (pressedModifiers is { Count: > 0 } && (ShowingQuickActionHints || !hasUntrackedModifier))
            UpdateQuickActionModifiers(new Hotkey(pressedModifiers));
        else
            ClearQuickActionHints();
    }

    public bool HandleKeyPress(Key key, Hotkey modifiers, bool isRepeat = false)
    {
        if (HasModalOperation)
            return false;

        if (key == Key.Esc)
        {
            ClearQuickActionHints();
            if (IsMultiSelecting)
                ExitMultiSelect();
            else
                window?.Hide();
            return true;
        }

        pressedModifiers?.IntersectWith(modifiers.Keys);
        var isModifier = key is Key.Ctrl or Key.Shift or Key.Alt or Key.Meta;
        if (isModifier)
        {
            if (isRepeat)
                return false;
            (pressedModifiers ??= []).Add(key);
        }
        if (HasUntrackedModifier(modifiers))
        {
            UpdatePressedModifierHints(hasUntrackedModifier: true);
            return false;
        }

        return DispatchHistoryHotkey(new Hotkey([.. modifiers.Keys, key]), modifiers, isModifier);
    }

    private bool DispatchHistoryHotkey(Hotkey hotkey, Hotkey modifiers, bool isModifier)
    {
        if (HistoryShortcutConfig.IsReserved(hotkey))
        {
            Close();
            return true;
        }

        var config = _configManager.GetConfig<HistoryShortcutConfig>();
        if (isModifier)
        {
            UpdateQuickActionPrefix(config, hotkey);
            return ShowingQuickActionHints;
        }
        UpdateQuickActionPrefix(config, modifiers);
        if (config.Match(hotkey) is { } action)
            return HandleShortcut(action, hotkey);
        return !IsMultiSelecting && SelectedFilter != HistoryFilterType.Transferring && TryStartQuickAction(config, hotkey);
    }

    private bool HandleShortcut(HistoryShortcutAction? action, Hotkey hotkey)
    {
        switch (action)
        {
            case HistoryShortcutAction.Search: window?.FocusSearch(); break;
            case HistoryShortcutAction.EditTitle:
            case HistoryShortcutAction.EditTags:
                HandleEditShortcut(action.Value);
                break;
            case HistoryShortcutAction.PreviousItem: NavigateUp(); break;
            case HistoryShortcutAction.NextItem: NavigateDown(); break;
            case HistoryShortcutAction.FirstItem: ScrollToTop(); break;
            case HistoryShortcutAction.LastItem: ScrollToBottom(); break;
            case HistoryShortcutAction.ToggleStar: HandleToggleStarShortcut(); break;
            case HistoryShortcutAction.ToggleStarredFilter: OnlyShowStarred = !OnlyShowStarred; break;
            case HistoryShortcutAction.ToggleTopmost: IsTopmost = !IsTopmost; break;
            case HistoryShortcutAction.Delete: HandleDeleteShortcut(); break;
            case HistoryShortcutAction.TogglePreview: ShowPreviewPanel = !ShowPreviewPanel; break;
            case HistoryShortcutAction.NextFilter: NavigateToNextFilter(); break;
            case HistoryShortcutAction.PreviousFilter: NavigateToPreviousFilter(); break;
            case HistoryShortcutAction.PreviousTag:
            case HistoryShortcutAction.NextTag:
            case HistoryShortcutAction.TagAbove:
            case HistoryShortcutAction.TagBelow:
            case HistoryShortcutAction.ToggleTagsExpanded:
                return HandleTagShortcut(action.Value);
            case HistoryShortcutAction.CopyAndPaste:
            case HistoryShortcutAction.Copy:
                if (SelectedItem is { } record)
                    _ = HandleCopyButtonAsync(record, action == HistoryShortcutAction.CopyAndPaste, hotkey);
                break;
            case HistoryShortcutAction.ExecuteRecommendedAction:
                if (SelectedItem is { } selectedItem)
                    _ = HandleRecommendedActionAsync(selectedItem);
                break;
            default: return false;
        }
        return true;
    }

    private void HandleEditShortcut(HistoryShortcutAction action)
    {
        if (IsMultiSelecting || SelectedItem is null || SelectedFilter == HistoryFilterType.Transferring)
            return;

        OnPopupOpened();
        if (action == HistoryShortcutAction.EditTitle)
            window?.ShowTitleEditor();
        else
            window?.ShowTagPicker();
    }

    private async void HandleToggleStarShortcut()
    {
        if (IsMultiSelecting)
            await ConfirmToggleSelectedStarredAsync();
        else
            await ToggleStarForSelectedItemAsync();
    }

    private async Task ToggleStarForSelectedItemAsync()
    {
        if (SelectedItem is not { } selectedItem)
            return;

        await ChangeStarStatus(selectedItem);
    }

    private async void HandleDeleteShortcut()
    {
        if (IsMultiSelecting)
            await ConfirmDeleteSelectedAsync();
        else
            await DeleteSelectedItemAsync();
    }

    private async Task DeleteSelectedItemAsync()
    {
        if (SelectedItem is not { } selectedItem)
            return;

        await DeleteItem(selectedItem);
    }

    public void OnPopupOpened() => ResetShortcutState();

    private void ResetShortcutState()
    {
        pressedModifiers = null;
        ClearQuickActionHints();
    }

    /// <summary>
    /// Applies the platform-independent effects of clicking a history record.
    /// Returns whether the view should mark the pointer event as handled.
    /// </summary>
    public bool HandleItemClick(
        HistoryRecordVM record,
        bool ctrlPressed,
        bool shiftPressed,
        bool primaryButtonPressed,
        bool middleButtonPressed,
        bool rightButtonPressed)
    {
        if (rightButtonPressed)
            return IsMultiSelecting;

        if (!primaryButtonPressed && !middleButtonPressed)
            return false;

        if (primaryButtonPressed)
            HandleRecordClick(record, ctrlPressed, shiftPressed);
        SelectSingleRecord(record);

        if (middleButtonPressed)
            ExecuteMouseAction(record, _configManager.GetConfig<HistoryShortcutConfig>().MiddleClickAction);

        return middleButtonPressed
            || (primaryButtonPressed
                && (IsMultiSelecting || ctrlPressed || shiftPressed));
    }

    public void HandleSelectionCheckBoxClick(HistoryRecordVM record)
    {
        ToggleRecordSelection(record);
        SelectSingleRecord(record);
    }

    public void HandleItemDoubleClick(HistoryRecordVM record)
    {
        if (IsMultiSelecting)
            return;

        ExecuteMouseAction(record, _configManager.GetConfig<HistoryShortcutConfig>().DoubleClickAction);
    }

    public void HandleImageDoubleClick(HistoryRecordVM record)
    {
        ViewImage(record);
    }

    private void ExecuteMouseAction(HistoryRecordVM record, HistoryMouseAction action)
    {
        switch (action)
        {
            case HistoryMouseAction.Copy: _ = HandleCopyButtonAsync(record, false); break;
            case HistoryMouseAction.CopyAndPaste: _ = HandleCopyButtonAsync(record, true); break;
            case HistoryMouseAction.ExecuteRecommendedAction: _ = HandleRecommendedActionAsync(record); break;
        }
    }
}
