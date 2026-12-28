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
            Remove(row.Key);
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

    public void SetFilterSelection(IEnumerable<HistorySelectionEntry> matching, bool select, IEnumerable<HistoryRecordVM> rows)
    {
        foreach (var entry in matching)
        {
            if (select)
                Select(entry.Key, entry.Starred);
            else
                Remove(entry.Key);
        }

        RefreshVisible(rows);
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
