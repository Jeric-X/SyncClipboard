using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.ObjectModel;

namespace SyncClipboard.Core.ViewModels;

/// <summary>Rows shared by the browser and selection. Only the browser mutates the list.</summary>
internal sealed class HistoryRows
{
    internal ObservableCollection<HistoryRecordVM> Mutable { get; } = [];
    public ReadOnlyObservableCollection<HistoryRecordVM> Items { get; }

    public HistoryRows() => Items = new(Mutable);

    internal void Clear()
    {
        foreach (var row in Mutable)
            row.DetachProgress();
        Mutable.Clear();
    }

    internal HistoryRecordVM? UpdateTransfer(TransferTask task, out HistoryRecordKey? key)
    {
        key = null;
        if (!Profile.ParseProfileId(task.ProfileId, out var type, out var hash))
            return null;
        key = new(type, hash);
        var row = Mutable.FirstOrDefault(item => item.Type == type &&
            string.Equals(item.Hash, hash, StringComparison.OrdinalIgnoreCase));
        row?.UpdateFromTask(task);
        return row;
    }
}
