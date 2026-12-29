using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.ObjectModel;

namespace SyncClipboard.Core.ViewModels;

/// <summary>One ordered result set. The cursor and live updates use the same query until the next reload.</summary>
internal sealed class HistoryPages(ObservableCollection<HistoryRecordVM> items, HistoryQueryPara query,
    bool byAccess, Action<HistoryRecordVM> initialize, Action<HistoryRecordVM> remove)
{
    private const int PageSize = 20;
    private DateTime? cursor;
    private Dictionary<HistoryRecordKey, HistoryRecordVM?>? pending;
    public bool End { get; private set; }

    public async Task LoadAsync(HistoryManager manager, CancellationToken token)
    {
        // A row may change after SQLite reads it and before this page reaches the UI.
        // Keep the latest event per key so a late page cannot restore stale content or a deleted row.
        var changes = pending = [];
        try
        {
            var records = await manager.GetHistoryAsync(query, cursor, PageSize, byAccess, token);
            token.ThrowIfCancellationRequested();
            var page = await Task.Run(() => records.Select(CreateRow).ToArray(), token);
            token.ThrowIfCancellationRequested();
            if (page.Length > 0)
                cursor = Time(page[^1]);
            End = page.Length < PageSize;

            // SQLite already applied the filters, stable ordering and exclusive cursor.
            foreach (var row in page)
            {
                if (!changes.ContainsKey(row.Key))
                {
                    initialize(row);
                    items.Add(row);
                }
            }
        }
        finally
        {
            pending = null;
            if (!token.IsCancellationRequested)
            {
                foreach (var row in changes.Values.OfType<HistoryRecordVM>())
                    Update(row);
            }
        }
    }

    private HistoryRecordVM CreateRow(HistoryRecord record) => new(record) { SortByLastAccessed = byAccess };

    public void MarkDeleted(HistoryRecordKey key) => pending?[key] = null;

    public void Update(HistoryRecordVM row)
    {
        if (pending is not null)
        {
            pending[row.Key] = row;
            return;
        }

        row.SortByLastAccessed = byAccess;
        var index = items.IndexOf(row);
        if (!BelongsToLoadedPage(row, index >= 0))
        {
            if (index >= 0)
                remove(items[index]);
            return;
        }

        if (index < 0)
        {
            initialize(row);
            items.Insert(InsertionIndex(row), row);
            return;
        }

        var existing = items[index];
        var target = Time(existing) == Time(row) ? index : InsertionIndex(row);
        existing.Update(row);
        if (target > index)
            target--;
        if (target != index)
            items.Move(index, target);
    }

    private bool BelongsToLoadedPage(HistoryRecordVM row, bool visible)
    {
        if (!End && Time(row) < cursor)
            return false;

        // An unstarred row stays in the favorites view until reload, unless it fails another filter.
        return query.Matches(row.Type, row.Stared, row.Text, row.Title, row.Tags ?? [],
            ignoreStarred: visible && query.Starred == true);
    }

    private DateTime Time(HistoryRecordVM row) => byAccess ? row.LastAccessed : row.Timestamp;

    private int InsertionIndex(HistoryRecordVM row)
    {
        int low = 0, high = items.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            var order = Time(items[mid]).CompareTo(Time(row));
            if (order < 0 || (order == 0 && items[mid].Id <= row.Id))
                high = mid;
            else
                low = mid + 1;
        }
        return low;
    }
}
