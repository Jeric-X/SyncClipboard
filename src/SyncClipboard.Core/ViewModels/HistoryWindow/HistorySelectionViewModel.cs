using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace SyncClipboard.Core.ViewModels;

/// <summary>History-list preview, multi-select gestures and batch commands.</summary>
public sealed partial class HistorySelectionViewModel : ObservableObject
{
    private readonly HistoryFiltersViewModel filters;
    private readonly HistoryManager historyManager;
    private readonly IThreadDispatcher threadDispatcher;
    private readonly Lazy<IMainWindowDialog> messages;
    private readonly IHistoryExportDialog exportDialog;
    private readonly HistoryOperationRunner operations;
    private readonly ReadOnlyObservableCollection<HistoryRecordVM> items;
    private readonly HistorySelection selectedHistoryRecords = new();
    private readonly CoalescingTask<int> selectionSummaryRefreshTask;
    private int summaryVersion;
    private CancellationTokenSource? multiSelectLongPressCancellation;
    private static readonly TimeSpan MultiSelectLongPressDelay = TimeSpan.FromMilliseconds(600);
    private HistoryRecordVM? selectedItem;

    internal HistorySelectionViewModel(HistoryFiltersViewModel filters, HistoryManager historyManager,
        IThreadDispatcher threadDispatcher, ILogger logger, IHistoryExportDialog exportDialog,
        Lazy<IMainWindowDialog> messages, HistoryOperationRunner operations, HistoryRows rows)
    {
        this.filters = filters;
        this.historyManager = historyManager;
        this.threadDispatcher = threadDispatcher;
        this.messages = messages;
        this.exportDialog = exportDialog;
        this.operations = operations;
        selectionSummaryRefreshTask = new(
            (_, latest) => latest,
            QuerySelectionCountsAsync,
            ex => logger.WriteAsync("Failed to refresh history selection summary:", ex.Message));
        items = rows.Items;
        ((INotifyCollectionChanged)items).CollectionChanged += OnHistoryItemsCollectionChanged;
    }

    /// <summary>The current preview/navigation record, independent of the batch selection.</summary>
    public HistoryRecordVM? SelectedItem
    {
        get => selectedItem;
        set
        {
            // Records with the same key can be different instances after an update.
            if (ReferenceEquals(selectedItem, value))
                return;

            OnPropertyChanging();
            selectedItem = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PreviewedHistoryItem));
        }
    }

    public HistoryRecordVM? PreviewedHistoryItem => SelectedItem;

    public HistoryRecordKey[] GetTagEditSelection() => IsMultiSelecting
        ? selectedHistoryRecords.Keys.ToArray()
        : SelectedItem is { } selected ? [selected.Key] : [];

    internal int SelectedIndex
    {
        get => SelectedItem is { } record ? items.IndexOf(record) : -1;
        set => SelectedItem = value >= 0 && value < items.Count ? items[value] : null;
    }

    public ReadOnlyObservableCollection<HistoryRecordVM> VisibleSelectedItems => selectedHistoryRecords.Visible;

    [ObservableProperty]
    private bool isMultiSelecting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedRecords), nameof(SelectionStatus))]
    [NotifyPropertyChangedFor(nameof(AreSelectedRecordsStarred), nameof(SelectionStarLabel))]
    [NotifyCanExecuteChangedFor(nameof(ExportSelectedCommand), nameof(ConfirmDeleteSelectedCommand), nameof(ConfirmToggleSelectedStarredCommand))]
    private int selectedHistoryCount;

    public bool HasSelectedRecords => SelectedHistoryCount > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreSelectedRecordsStarred), nameof(SelectionStarLabel))]
    private int selectedStarredHistoryCount;

    public bool AreSelectedRecordsStarred => HasSelectedRecords && SelectedStarredHistoryCount == SelectedHistoryCount;
    public string SelectionStarLabel => AreSelectedRecordsStarred ? Strings.HistoryMultiSelectUnstar : Strings.HistoryMultiSelectStar;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionStatus))]
    private int selectedInCurrentFilterCount;

    public string SelectionStatus => SelectedInCurrentFilterCount < SelectedHistoryCount
        ? string.Format(Strings.HistoryMultiSelectFilteredStatus, SelectedHistoryCount, SelectedInCurrentFilterCount)
        : string.Format(Strings.HistoryMultiSelectStatus, SelectedHistoryCount);

    /// <summary>True, false or null for checked, unchecked and partial current-filter selection.</summary>
    [ObservableProperty]
    private bool? isCurrentFilterFullySelected = false;

    private async void OnHistoryItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move)
            return;

        selectedHistoryRecords.OnRowsChanged(e);
        if (e.Action == NotifyCollectionChangedAction.Reset)
            ClearSelectedItem();

        // Paging changes which instances are visible, never the database-wide counts.
        if (CanSelectCurrentFilter && filters.SelectedFilter == HistoryFilterType.Transferring)
            RequestSelectionSummaryRefresh();

        if (e.Action != NotifyCollectionChangedAction.Add || items.Count != 1)
            return;

        // Wait for the list control to consume the first row before setting its selection.
        await Task.Yield();
        if (!IsMultiSelecting && SelectedItem is null && items.Count > 0)
            SelectedIndex = 0;
    }

    public void HandleRecordClick(HistoryRecordVM record, bool ctrlPressed, bool shiftPressed)
    {
        if (!IsMultiSelecting && !ctrlPressed && !shiftPressed)
            return;

        var initial = IsMultiSelecting ? null : SelectedItem;
        IsMultiSelecting = true;
        if (initial is not null)
            selectedHistoryRecords.Select(initial);

        var rangeSelected = shiftPressed && selectedHistoryRecords.TrySelectRange(items, record);
        if (!rangeSelected && initial?.Key != record.Key)
            selectedHistoryRecords.Toggle(record);
        UserSelectionChanged();
    }

    /// <summary>Sets the preview and keyboard focus to one visible history record.</summary>
    public bool SelectSingleRecord(HistoryRecordVM record)
    {
        var index = items.IndexOf(record);
        if (index < 0)
            return false;

        SelectedItem = items[index];
        return true;
    }

    internal HistoryRecordVM? PrepareSelectionForRecordRemoval(HistoryRecordVM removedRecord)
    {
        if (!ReferenceEquals(SelectedItem, removedRecord))
            return null;

        var index = items.IndexOf(removedRecord);
        ClearSelectedItem();
        if (IsMultiSelecting || index < 0)
            return null;
        if (index + 1 < items.Count)
            return items[index + 1];
        return index > 0 ? items[index - 1] : null;
    }

    internal void ClearSelectedItem() => SelectedItem = null;

    [RelayCommand]
    public Task DeleteItem(HistoryRecordVM record) => historyManager.DeleteHistory(record.Key);

    [RelayCommand]
    public void EnterMultiSelect(HistoryRecordVM record)
    {
        // A menu can stay open while a page is replaced or a record is removed.
        var index = items.IndexOf(record);
        if (index < 0)
            return;
        IsMultiSelecting = true;
        selectedHistoryRecords.Select(items[index]);
        UserSelectionChanged();
    }

    public void BeginMultiSelectLongPress(HistoryRecordVM record)
    {
        if (IsMultiSelecting)
            return;

        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        ReplaceLongPress(cancellation);
        _ = EnterMultiSelectAfterLongPressAsync(record, cancellation, token);
    }

    public void CancelMultiSelectLongPress() => ReplaceLongPress(null);

    private void ReplaceLongPress(CancellationTokenSource? next)
    {
        using var previous = Interlocked.Exchange(ref multiSelectLongPressCancellation, next);
        previous?.Cancel();
    }

    private async Task EnterMultiSelectAfterLongPressAsync(
        HistoryRecordVM record, CancellationTokenSource cancellation, CancellationToken token)
    {
        try
        {
            await Task.Delay(MultiSelectLongPressDelay, token);
            await threadDispatcher.RunOnMainThreadAsync(() =>
            {
                if (!token.IsCancellationRequested && !IsMultiSelecting
                    && items.Contains(record, ReferenceEqualityComparer.Instance))
                    EnterMultiSelect(record);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (Interlocked.CompareExchange(ref multiSelectLongPressCancellation, null, cancellation) == cancellation)
                cancellation.Dispose();
        }
    }

    public void ToggleRecordSelection(HistoryRecordVM record)
    {
        selectedHistoryRecords.Toggle(record);
        UserSelectionChanged();
    }

    private bool CanSelectCurrentFilter { get; set; } = true;

    internal void SetFilterSelectionAvailable(bool available)
    {
        if (CanSelectCurrentFilter != available)
        {
            CanSelectCurrentFilter = available;
            ToggleCurrentFilterSelectionCommand.NotifyCanExecuteChanged();
        }
        RequestSelectionSummaryRefresh();
    }

    public async Task SetCurrentFilterSelectionAsync(bool select)
    {
        if (!CanSelectCurrentFilter)
            return;

        var version = summaryVersion;
        var count = await selectedHistoryRecords.SetFilterSelectionAsync(select, GetSelectionTargetsAsync, items);
        if (count is not int total)
            return;

        PublishSelectionTotals();
        if (version != summaryVersion)
        {
            // The filter or the data changed while reading the original command's targets.
            await RefreshSelectionSummaryAsync();
            return;
        }

        // This query covered the entire filter. Reuse its result instead of counting it again.
        summaryVersion++;
        SetFilterCounts(total, select ? total : 0);
    }

    private Task<List<HistorySelectionEntry>> GetSelectionTargetsAsync()
    {
        if (filters.SelectedFilter == HistoryFilterType.Transferring)
            return Task.FromResult(items.Select(row => new HistorySelectionEntry(row.Key, row.Stared)).ToList());
        var (query, byAccess) = filters.Snapshot();
        return historyManager.GetHistorySelectionAsync(query, byAccess);
    }

    [RelayCommand]
    public void ExitMultiSelect()
    {
        selectedHistoryRecords.Clear();
        IsMultiSelecting = false;
        UserSelectionChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSelectCurrentFilter))]
    private Task ToggleCurrentFilterSelectionAsync() => SetCurrentFilterSelectionAsync(IsCurrentFilterFullySelected != true);

    internal event Action? ExportOpening;

    [RelayCommand(CanExecute = nameof(HasSelectedRecords))]
    private Task ExportSelectedAsync() =>
        HasSelectedRecords ? ShowExportDialogAsync(selectedHistoryRecords.Keys.ToArray()) : Task.CompletedTask;

    internal Task ShowExportDialogAsync(IReadOnlyList<HistoryRecordKey> records)
    {
        ExportOpening?.Invoke();
        return exportDialog.ShowAsync(records, fromHistoryWindow: true);
    }

    private Task<bool> ConfirmBatchAsync(string title, string message, int count) =>
        messages.Value.ShowConfirmationAsync(title, string.Format(message, count));

    [RelayCommand(CanExecute = nameof(HasSelectedRecords))]
    internal async Task ConfirmDeleteSelectedAsync()
    {
        if (!HasSelectedRecords)
            return;

        var keys = selectedHistoryRecords.Keys.ToArray();
        if (!await ConfirmBatchAsync(Strings.HistoryMultiSelectDelete, Strings.HistoryMultiSelectDeleteConfirmMessage, keys.Length))
            return;

        try
        {
            await operations.RunAsync("delete selected history records", async token =>
            {
                foreach (var key in keys)
                {
                    await historyManager.DeleteHistory(key, token);
                    selectedHistoryRecords.Remove(key);
                }
            });
        }
        finally
        {
            selectedHistoryRecords.RefreshVisible(items);
            RefreshSelection();
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRecords))]
    internal async Task ConfirmToggleSelectedStarredAsync()
    {
        if (!HasSelectedRecords)
            return;

        var keys = selectedHistoryRecords.Keys.ToArray();
        var isUnstar = AreSelectedRecordsStarred;
        var message = isUnstar ? Strings.HistoryMultiSelectUnstarConfirmMessage : Strings.HistoryMultiSelectStarConfirmMessage;
        if (!await ConfirmBatchAsync(SelectionStarLabel, message, keys.Length))
            return;

        // HistoryUpdated reports only the records that still existed when the change was saved.
        await historyManager.SetStarredAsync(keys, !isUnstar);
    }

    internal void ApplySelectionToRecord(HistoryRecordVM record)
    {
        selectedHistoryRecords.UpdateStarred(record.Key, record.Stared);
        SelectedStarredHistoryCount = selectedHistoryRecords.StarredCount;
    }

    internal void RemoveKey(HistoryRecordKey key)
    {
        selectedHistoryRecords.Remove(key);
        RefreshSelection();
    }

    private void PublishSelectionTotals()
    {
        SelectedHistoryCount = selectedHistoryRecords.Keys.Count;
        SelectedStarredHistoryCount = selectedHistoryRecords.StarredCount;
    }

    private void UserSelectionChanged()
    {
        selectedHistoryRecords.CancelFilterSelection();
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        PublishSelectionTotals();
        RequestSelectionSummaryRefresh();
    }

    internal void RequestSelectionSummaryRefresh() => _ = RefreshSelectionSummaryAsync();

    internal Task RefreshSelectionSummaryAsync()
    {
        var version = ++summaryVersion;
        if (!CanSelectCurrentFilter || !HasSelectedRecords)
            SetFilterCounts(0, 0);
        else if (filters.SelectedFilter == HistoryFilterType.Transferring)
            SetFilterCounts(items.Count, items.Count(selectedHistoryRecords.Contains));
        else
            return selectionSummaryRefreshTask.RunAsync(version);
        return Task.CompletedTask;
    }

    private async Task QuerySelectionCountsAsync(int version, CancellationToken token)
    {
        // SQLite can complete synchronously. Coalesce this UI batch before copying keys and counting.
        if (SynchronizationContext.Current is not null)
            await Task.Yield();

        // Coalescing limits pending work. A running query can still finish after a filter change or exit.
        if (version != summaryVersion)
            return;
        var (total, selected) = await historyManager.GetHistorySelectionCountsAsync(
            filters.Snapshot().Query, selectedHistoryRecords.Keys.ToArray(), token);
        if (version == summaryVersion)
            SetFilterCounts(total, selected);
    }

    private void SetFilterCounts(int total, int selected)
    {
        SelectedInCurrentFilterCount = selected;
        IsCurrentFilterFullySelected = selected == 0 ? false : selected == total ? true : null;
    }
}
