using ObservableCollections;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

internal sealed class HistoryPages(ObservableList<HistoryRecordVM> items)
{
    private DateTime? cursor;
    public bool End { get; private set; }

    public void Reset()
    {
        cursor = null;
        End = false;
        items.Clear();
    }

    public async Task LoadAsync(HistoryManager manager, HistoryQueryPara query, bool sortByLastAccessed,
        int size, Action<HistoryRecordVM> initialize, Action<HistoryRecordVM> update, CancellationToken token)
    {
        var records = await manager.GetHistoryAsync(query, cursor, size, sortByLastAccessed, token);
        token.ThrowIfCancellationRequested();
        if (records.Count == 0)
        {
            End = true;
            return;
        }

        var page = await Task.Run(() => records.Select(record =>
        {
            var vm = new HistoryRecordVM(record) { SortByLastAccessed = sortByLastAccessed };
            initialize(vm);
            return vm;
        }).ToArray(), token);
        token.ThrowIfCancellationRequested();
        cursor = Time(page[^1], sortByLastAccessed);
        foreach (var vm in page)
            update(vm);
        End = page.Length < size;
    }

    public bool Contains(HistoryRecordVM item, bool byAccess) => End || cursor is null || Time(item, byAccess) >= cursor;

    private static DateTime Time(HistoryRecordVM item, bool byAccess) => byAccess ? item.LastAccessed : item.Timestamp;

    public bool HasMoved(HistoryRecordVM item, int index, bool byAccess)
    {
        var time = Time(item, byAccess);
        return (index > 0 && Time(items[index - 1], byAccess) < time)
            || (index + 1 < items.Count && Time(items[index + 1], byAccess) > time);
    }

    public void Insert(HistoryRecordVM item, bool byAccess)
    {
        var time = Time(item, byAccess);
        int low = 0, high = items.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (Time(items[mid], byAccess) <= time)
                high = mid;
            else
                low = mid + 1;
        }
        items.Insert(low, item);
    }
}
