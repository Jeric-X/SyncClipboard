using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public partial class HistoryViewModel
{
    private void Navigate(int direction, int columns = 1)
    {
        var count = Browser.HistoryItems.Count;
        if (Selection.IsMultiSelecting || count == 0)
            return;

        var index = Selection.SelectedIndex;
        if (index < 0)
        {
            ScrollToTop();
            return;
        }

        // Clamp the row first so pressing Up or Down at an edge keeps the current column.
        var (row, column) = Math.DivRem(index, columns);
        var targetRow = Math.Clamp(row + direction, 0, (count - 1) / columns);
        var rowStart = targetRow * columns;
        ScrollTo(Math.Min(rowStart + column, count - 1));
    }

    [RelayCommand]
    public void ScrollToTop() => ScrollTo(0);

    private void ScrollTo(int index)
    {
        if (Browser.HistoryItems.Count == 0)
            return;

        Selection.SelectedIndex = index;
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
        if (!Filters.Categories.IsSettingsOpen && pressedModifiers is { Count: > 0 } &&
            (ShowingQuickActionHints || !hasUntrackedModifier))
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
            HandleEscape();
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

    private void HandleEscape()
    {
        ClearQuickActionHints();
        if (Filters.Categories.IsSettingsOpen)
        {
            Filters.Categories.CloseSettings();
            window?.FocusSearch();
        }
        else if (Selection.IsMultiSelecting)
        {
            Selection.ExitMultiSelect();
        }
        else
        {
            window?.Hide();
        }
    }

    private bool DispatchHistoryHotkey(Hotkey hotkey, Hotkey modifiers, bool isModifier)
    {
        if (HistoryShortcutConfig.IsReserved(hotkey))
        {
            Close();
            return true;
        }

        var config = _configManager.GetConfig<HistoryShortcutConfig>();
        var action = isModifier ? null : config.Match(hotkey);
        if (action is HistoryShortcutAction.ZoomIn or HistoryShortcutAction.ZoomOut)
        {
            StepUiScale(increase: action == HistoryShortcutAction.ZoomIn);
            return true;
        }
        if (Filters.Categories.IsSettingsOpen)
            return false;

        if (isModifier)
        {
            UpdateQuickActionPrefix(config, hotkey);
            return ShowingQuickActionHints;
        }
        UpdateQuickActionPrefix(config, modifiers);
        if (action.HasValue)
            return HandleShortcut(action.Value, hotkey);
        if (!Selection.IsMultiSelecting && Filters.SelectedFilter != HistoryFilterType.Transferring && TryStartQuickAction(config, hotkey))
            return true;

        return TryNavigateGalleryHorizontally(hotkey);
    }

    private bool TryNavigateGalleryHorizontally(Hotkey hotkey)
    {
        if (hotkey.Keys is not [Key.Left or Key.Right] || !ShowImageGallery || window.IsEditingSearch)
            return false;

        Navigate(hotkey.Keys[0] == Key.Left ? -1 : 1);
        return true;
    }

    private bool HandleShortcut(HistoryShortcutAction action, Hotkey hotkey)
    {
        switch (action)
        {
            case HistoryShortcutAction.Search: window?.FocusSearch(); break;
            case HistoryShortcutAction.EditTitle:
            case HistoryShortcutAction.EditTags:
                HandleEditShortcut(action);
                break;
            case HistoryShortcutAction.PreviousItem:
            case HistoryShortcutAction.NextItem:
                var columns = hotkey.Keys is [Key.Up or Key.Down] && ShowImageGallery ? window.GalleryColumnCount : 1;
                Navigate(action == HistoryShortcutAction.PreviousItem ? -1 : 1, columns);
                break;
            case HistoryShortcutAction.FirstItem: ScrollToTop(); break;
            case HistoryShortcutAction.LastItem: ScrollTo(Browser.HistoryItems.Count - 1); break;
            case HistoryShortcutAction.ToggleStar: HandleToggleStarShortcut(); break;
            case HistoryShortcutAction.ToggleStarredFilter: Filters.OnlyShowStarred = !Filters.OnlyShowStarred; break;
            case HistoryShortcutAction.ToggleTopmost: IsTopmost = !IsTopmost; break;
            case HistoryShortcutAction.Delete: HandleDeleteShortcut(); break;
            case HistoryShortcutAction.TogglePreview: ShowPreviewPanel = !ShowPreviewPanel; break;
            case HistoryShortcutAction.NextFilter: Filters.NavigateToNextFilter(); break;
            case HistoryShortcutAction.PreviousFilter: Filters.NavigateToPreviousFilter(); break;
            case HistoryShortcutAction.PreviousTag:
            case HistoryShortcutAction.NextTag:
            case HistoryShortcutAction.TagAbove:
            case HistoryShortcutAction.TagBelow:
            case HistoryShortcutAction.ToggleTagsExpanded:
                return HandleTagShortcut(action);
            case HistoryShortcutAction.CopyAndPaste:
            case HistoryShortcutAction.Copy:
                if (Selection.SelectedItem is { } record)
                    _ = HandleCopyButtonAsync(record, action == HistoryShortcutAction.CopyAndPaste, hotkey);
                break;
            case HistoryShortcutAction.ExecuteRecommendedAction:
                if (Selection.SelectedItem is { } selectedItem)
                    _ = Actions.HandleRecommendedActionAsync(selectedItem);
                break;
            default: return false;
        }
        return true;
    }

    private bool HandleTagShortcut(HistoryShortcutAction action)
    {
        if (!Filters.HasTagFilters || HasModalOperation)
            return false;

        switch (action)
        {
            case HistoryShortcutAction.PreviousTag:
            case HistoryShortcutAction.NextTag:
                window?.NavigateTagFilter(action == HistoryShortcutAction.NextTag);
                break;
            case HistoryShortcutAction.TagAbove:
            case HistoryShortcutAction.TagBelow:
                window?.NavigateTagFilterVertically(action == HistoryShortcutAction.TagBelow);
                break;
            case HistoryShortcutAction.ToggleTagsExpanded:
                window?.ToggleTagBarExpanded();
                break;
            default:
                return false;
        }
        return true;
    }

    public double? NavigateTag(HistoryTagLayout layout, bool forward, bool vertical) =>
        HasModalOperation ? null : Filters.NavigateTag(layout, forward, vertical);

    private void HandleEditShortcut(HistoryShortcutAction action)
    {
        if (Selection.IsMultiSelecting || Selection.SelectedItem is null || Filters.SelectedFilter == HistoryFilterType.Transferring)
            return;

        OnPopupOpened();
        if (action == HistoryShortcutAction.EditTitle)
            window?.ShowTitleEditor();
        else
            window?.ShowTagPicker();
    }

    private async void HandleToggleStarShortcut()
    {
        if (Selection.IsMultiSelecting)
            await Selection.ConfirmToggleSelectedStarredAsync();
        else if (Selection.SelectedItem is { } row)
            await Actions.ChangeStarStatus(row);
    }

    private async void HandleDeleteShortcut()
    {
        if (Selection.IsMultiSelecting)
            await Selection.ConfirmDeleteSelectedAsync();
        else if (Selection.SelectedItem is { } row)
            await Selection.DeleteItem(row);
    }

    public void OnPopupOpened() => ResetShortcutState();

    private void ResetShortcutState()
    {
        pressedModifiers = null;
        ClearQuickActionHints();
    }

    internal void HandleItemMiddleClick(HistoryRecordVM record) =>
        ExecuteMouseAction(record, _configManager.GetConfig<HistoryShortcutConfig>().MiddleClickAction);

    public void HandleSelectionCheckBoxClick(HistoryRecordVM record)
    {
        Selection.ToggleRecordSelection(record);
        Selection.SelectSingleRecord(record);
    }

    public void HandleItemDoubleClick(HistoryRecordVM record)
    {
        if (Selection.IsMultiSelecting)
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
            case HistoryMouseAction.ExecuteRecommendedAction: _ = Actions.HandleRecommendedActionAsync(record); break;
        }
    }
}
