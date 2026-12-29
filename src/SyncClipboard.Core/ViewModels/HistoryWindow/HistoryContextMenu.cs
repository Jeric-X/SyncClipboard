using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public interface IHistoryMenuView
{
    Task EditTitleAsync(HistoryRecordVM record);
    Task EditRecordShortcutAsync(HistoryRecordVM record);
    Task EditTagsAsync();
    void ShowTagPicker();
    Task RenameTagAsync(string name);
    Task DeleteTagAsync(string name);
    Task EditTagBarAsync();
}

public readonly record struct HistoryMenuEntry(string? Text, IRelayCommand? Command, object? Parameter = null)
{
    public static HistoryMenuEntry Separator => default;
}

/// <summary>Both native menus use the same item order, selection scope and commands.</summary>
public sealed class HistoryContextMenu(HistorySelectionViewModel selection, HistoryRecordActions actions, IHistoryMenuView view)
{
    public async Task<IReadOnlyList<HistoryMenuEntry>?> ForRecordAsync(HistoryRecordVM record)
    {
        var multiple = selection.IsMultiSelecting;
        var entries = new List<HistoryMenuEntry>();
        if (!multiple)
        {
            if (!selection.SelectSingleRecord(record))
                return null;
            var available = await actions.BuildActionsAsync(record);
            if (selection.IsMultiSelecting || !ReferenceEquals(selection.SelectedItem, record))
                return null;

            AddActions(entries, available);
            if (entries.Count > 0)
                entries.Add(HistoryMenuEntry.Separator);
            entries.Add(new(record.TitleActionText, new AsyncRelayCommand(() => view.EditTitleAsync(record))));
            entries.Add(new(Strings.RecordPasteShortcut, new AsyncRelayCommand(() => view.EditRecordShortcutAsync(record))));
        }

        entries.Add(new(Strings.HistoryTagsEdit, multiple
            ? new AsyncRelayCommand(view.EditTagsAsync, () => selection.HasSelectedRecords)
            : new RelayCommand(view.ShowTagPicker, () => selection.SelectedItem?.Key == record.Key)));
        entries.AddRange(RecordCommands(record));
        AddActions(entries, actions.BuildDiagnosticActions(record));
        return entries;
    }

    public IEnumerable<HistoryMenuEntry> ForTag(string? name)
    {
        if (name is not null)
        {
            yield return new(Strings.HistoryTagRename, new AsyncRelayCommand(() => view.RenameTagAsync(name)));
            yield return new(Strings.HistoryTagDelete, new AsyncRelayCommand(() => view.DeleteTagAsync(name)));
            yield return HistoryMenuEntry.Separator;
        }
        yield return new(Strings.HistoryTagBarEditPins, new AsyncRelayCommand(view.EditTagBarAsync));
    }

    private static void AddActions(List<HistoryMenuEntry> entries, List<MenuItem> actions)
    {
        if (entries.Count != 0 && actions.Count != 0)
            entries.Add(HistoryMenuEntry.Separator);
        foreach (var action in actions)
            entries.Add(new(action.Text, action.Action is { } run ? new RelayCommand(run) : null));
    }

    internal HistoryMenuEntry[] RecordCommands(HistoryRecordVM record)
    {
        if (selection.IsMultiSelecting)
        {
            return
            [
                new(Strings.HistoryMultiSelectDelete, selection.ConfirmDeleteSelectedCommand),
                new(selection.SelectionStarLabel, selection.ConfirmToggleSelectedStarredCommand),
                new(Strings.HistoryExportSelected, selection.ExportSelectedCommand),
                new(Strings.HistoryMultiSelectAll, selection.ToggleCurrentFilterSelectionCommand),
                new(Strings.HistoryMultiSelectExit, selection.ExitMultiSelectCommand)
            ];
        }

        return
        [
            new(Strings.HistoryMultiSelectDelete, selection.DeleteItemCommand, record),
            new(record.Stared ? Strings.HistoryMultiSelectUnstar : Strings.HistoryMultiSelectStar, actions.ChangeStarStatusCommand, record),
            new(Strings.HistoryExportSelected, new AsyncRelayCommand(() => selection.ShowExportDialogAsync([record.Key]))),
            new(Strings.HistoryMultiSelectEnter, selection.EnterMultiSelectCommand, record)
        ];
    }
}
