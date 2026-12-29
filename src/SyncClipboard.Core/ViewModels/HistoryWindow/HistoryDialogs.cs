using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;
using System.ComponentModel;

namespace SyncClipboard.Core.ViewModels;

public sealed class HistoryDialogs(HistoryViewModel history, HistoryManager manager,
    IMainWindowDialog messages, Action restoreFocus)
{
    private async Task RunAsync(string title, Func<Task> action, bool focusSearch = true)
    {
        if (history.HasModalOperation)
            return;

        using var hold = history.HoldForModalOperation();
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(title, ex.Message);
        }
        finally
        {
            if (focusSearch)
                restoreFocus();
        }
    }

    public Task EditShortcutAsync(HistoryShortcutSettingsViewModel model, HistoryShortcutSetting setting,
        Func<Task> showEditor) => RunAsync(setting.Name, async () =>
    {
        model.BeginEditShortcut(setting);
        await showEditor();
    }, focusSearch: false);

    public Task ResetShortcutAsync(HistoryShortcutSettingsViewModel model, HistoryShortcutSetting? setting) =>
        RunAsync(Strings.HistoryShortcutSettings, () => setting is null
            ? model.ResetHistoryShortcutsCommand.ExecuteAsync(null)
            : model.ResetShortcutCommand.ExecuteAsync(setting), focusSearch: false);

    public Task EditRecordShortcutAsync(HistoryRecordVM record, Func<HistoryRecordShortcutEditor, Task<bool>> show)
    {
        if (history.Selection.IsMultiSelecting)
            return Task.CompletedTask;
        return RunAsync(Strings.RecordPasteShortcut, async () =>
        {
            var editor = history.CreateRecordShortcutEditor(record.Key);
            while (await show(editor))
            {
                if (await editor.TrySaveAsync(messages))
                    break;
            }
        });
    }

    public Task EditTitleAsync(HistoryRecordVM record, Func<string, string?, Task<string?>> show)
    {
        if (history.Selection.IsMultiSelecting)
            return Task.CompletedTask;
        var title = record.TitleActionText;
        return RunAsync(title, async () =>
        {
            // An empty string clears an existing title. Only null means cancellation.
            if (await show(title, record.Title) is { } text)
                await history.Actions.SetTitleAsync(record.Key, text);
        });
    }

    public Task RenameTagAsync(string name, Func<HistoryTagRenameViewModel, Task> show) =>
        RunAsync(Strings.HistoryTagRename, () => show(new(name, (next, merge) => history.Filters.RenameTagAsync(name, next, merge))));

    public Task DeleteTagAsync(string name) => RunAsync(Strings.HistoryTagDelete, async () =>
    {
        var prompt = string.Format(Strings.HistoryTagDeleteConfirmation, name);
        if (await messages.ShowConfirmationAsync(Strings.HistoryTagDelete, prompt))
            await history.Filters.DeleteTagAsync(name);
    });

    public Task EditTagBarAsync(Func<HistoryTagBarSettingsViewModel, Func<Task>, Task> show) =>
        RunAsync(Strings.HistoryTagBarSettings, async () =>
        {
            var counts = await manager.GetTagCountsAsync();
            var editor = new HistoryTagBarSettingsViewModel(counts, history.Filters.PinnedTags, history.Filters.ShowTagCounts);
            await show(editor, () => history.Filters.SetPinnedTagsAsync(editor.PinnedNames));
        }, focusSearch: false);

    public Task EditTagsAsync(Func<HistoryTagEditorViewModel, Func<Task>, Task> show, bool focusSearch) =>
        RunAsync(Strings.HistoryTagsEdit, async () =>
        {
            var keys = history.Selection.GetTagEditSelection();
            var assignments = keys.Length == 0 ? [] : await manager.GetTagAssignmentsAsync(keys);
            if (assignments.Count == 0)
            {
                await messages.ShowMessageAsync(Strings.HistoryTagsEdit, Strings.HistoryTagsNoSelection);
                return;
            }
            var counts = await manager.GetTagCountsAsync();
            var editor = new HistoryTagEditorViewModel(counts.Keys, assignments, history.Filters.PinnedTags);
            await show(editor, () => manager.EditTagsAsync(keys, editor.Added, editor.Removed));
        }, focusSearch);

    private HistoryRecordVM? GetTagPickerRow(HistoryRecordVM? original = null)
    {
        if (history.Selection.IsMultiSelecting)
            return null;

        // A refresh can replace the row with a new instance for the same key.
        var current = history.Selection.SelectedItem;
        if (original is not null && current?.Key != original.Key)
            return null;
        return current;
    }

    public Task ShowTagPickerAsync(Func<HistoryRecordVM, HistoryTagPickerViewModel, CancellationToken, Task> show)
    {
        if (GetTagPickerRow() is not { } record)
            return Task.CompletedTask;
        return RunAsync(Strings.HistoryTagsEdit, async () =>
        {
            var picker = await history.Filters.CreateTagPickerAsync(record.Key);
            if (picker is null || GetTagPickerRow(record) is not { } current)
                return;

            using var lifetime = new CancellationTokenSource();
            void SelectionChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (GetTagPickerRow(record) is null)
                    lifetime.Cancel();
            }
            history.Selection.PropertyChanged += SelectionChanged;
            using var subscription = new ScopeGuard(() => history.Selection.PropertyChanged -= SelectionChanged);
            await show(current, picker, lifetime.Token);
        }, focusSearch: false);
    }

    public Task HandleCategoryActionAsync(HistoryCategoryRequest request,
        Func<HistoryCategoryEditorViewModel, Task> showEditor) => RunAsync(Strings.HistoryCategoryManage, async () =>
    {
        switch (request)
        {
            case HistoryCategoryRequest.Edit edit:
                await showEditor(history.Filters.CreateCategoryEditor(edit.Rule));
                break;
            case HistoryCategoryRequest.Delete delete:
                var prompt = string.Format(Strings.HistoryCategoryConfirm, delete.Rule.Name);
                if (await messages.ShowConfirmationAsync(Strings.HistoryCategoryDelete, prompt))
                    history.Filters.Categories.Delete(delete.Rule);
                break;
        }
    }, focusSearch: false);
}
