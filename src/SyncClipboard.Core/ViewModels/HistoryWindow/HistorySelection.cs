using SyncClipboard.Core.Models;
using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace SyncClipboard.Core.ViewModels;

/// <summary>
/// A selection spans filters and pages. Only rows currently loaded by the window have a UI instance.
/// </summary>
internal sealed class HistorySelection
{
    private readonly Dictionary<HistoryRecordKey, bool> starredByKey = [];
    private readonly ObservableCollection<HistoryRecordVM> visible = [];
    private HistoryRecordKey? anchor;
    // A live update overrides a late query result. A null value means the record was deleted.
    private Dictionary<HistoryRecordKey, bool?>? pendingChanges;

    public HistorySelection() => Visible = new(visible);

    public ReadOnlyObservableCollection<HistoryRecordVM> Visible { get; }
    public IReadOnlyCollection<HistoryRecordKey> Keys => starredByKey.Keys;
    public int StarredCount { get; private set; }

    public bool Contains(HistoryRecordVM row) => starredByKey.ContainsKey(row.Key);

    public void OnRowsChanged(NotifyCollectionChangedEventArgs change)
    {
        if (change.Action == NotifyCollectionChangedAction.Reset)
            ResetVisible();
        foreach (var row in change.OldItems?.OfType<HistoryRecordVM>() ?? [])
            Detach(row);
        foreach (var row in change.NewItems?.OfType<HistoryRecordVM>() ?? [])
            Attach(row);
    }

    private void Attach(HistoryRecordVM row) => SetVisible(row, Contains(row));

    private void Detach(HistoryRecordVM row) => SetVisible(row, false);

    private void ResetVisible()
    {
        if (visible.Count == 0)
            return;

        foreach (var row in visible)
            row.IsSelected = false;
        visible.Clear();
    }

    private void SetVisible(HistoryRecordVM row, bool selected)
    {
        if (row.IsSelected == selected)
            return;

        row.IsSelected = selected;
        if (selected)
            visible.Add(row);
        else
            visible.Remove(row);
    }

    public void Clear()
    {
        anchor = null;
        starredByKey.Clear();
        StarredCount = 0;
        ResetVisible();
    }

    public void Remove(HistoryRecordKey key)
    {
        pendingChanges?[key] = null;
        Deselect(key);
    }

    private void Deselect(HistoryRecordKey key)
    {
        if (starredByKey.Remove(key, out var starred) && starred)
            StarredCount--;
        if (anchor == key)
            anchor = null;
    }

    private void Select(HistoryRecordKey key, bool starred)
    {
        starredByKey.TryGetValue(key, out var previous);
        if (starred != previous)
            StarredCount += starred ? 1 : -1;
        starredByKey[key] = starred;
    }

    public void UpdateStarred(HistoryRecordKey key, bool starred)
    {
        pendingChanges?[key] = starred;
        if (starredByKey.ContainsKey(key))
            Select(key, starred);
    }

    public void Select(HistoryRecordVM row)
    {
        anchor = row.Key;
        Select(row.Key, row.Stared);
        Attach(row);
    }

    public void Toggle(HistoryRecordVM row)
    {
        if (Contains(row))
        {
            Deselect(row.Key);
            Detach(row);
        }
        else
            Select(row);

        // Shift-click extends from the last click even if that click deselected the row.
        anchor = row.Key;
    }

    public bool TrySelectRange(ReadOnlyObservableCollection<HistoryRecordVM> rows, HistoryRecordVM target)
    {
        if (anchor is null)
            return false;

        var start = 0;
        while (start < rows.Count && rows[start].Key != anchor)
            start++;
        var end = rows.IndexOf(target);
        if (start == rows.Count || end < 0)
            return false;

        for (var i = Math.Min(start, end); i <= Math.Max(start, end); i++)
        {
            var row = rows[i];
            Select(row.Key, row.Stared);
            Attach(row);
        }
        return true;
    }

    public void CancelFilterSelection() => pendingChanges = null;

    public async Task<int?> SetFilterSelectionAsync(bool select, Func<Task<List<HistorySelectionEntry>>> getTargets,
        IEnumerable<HistoryRecordVM> rows)
    {
        var changes = pendingChanges = [];
        try
        {
            if (!select && starredByKey.Count == 0)
                return null;

            var matches = await getTargets();
            // User input supersedes this request. Background events only amend its result.
            if (pendingChanges != changes)
                return null;

            foreach (var entry in matches)
            {
                if (!select)
                    Deselect(entry.Key);
                else if (changes.GetValueOrDefault(entry.Key, entry.Starred) is bool starred)
                    Select(entry.Key, starred);
            }
            RefreshVisible(rows);
            return matches.Count;
        }
        finally
        {
            if (pendingChanges == changes)
                pendingChanges = null;
        }
    }

    public void RefreshVisible(IEnumerable<HistoryRecordVM> rows)
    {
        // Batch deselection can clear the native selection in one notification.
        if (!visible.Any(Contains))
            ResetVisible();
        foreach (var row in rows)
            Attach(row);
    }
}
