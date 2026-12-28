using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace SyncClipboard.Core.ViewModels;

/// <summary>History-list preview, multi-select gestures and batch commands.</summary>
public partial class HistoryViewModel
{
    private readonly HistorySelection selectedHistoryRecords = new();
    private CoalescingTask<int> selectionSummaryRefreshTask = null!;
    private int summaryVersion;
    private int filterSelectionRequest;
    private CancellationTokenSource? multiSelectLongPressCancellation;
    private static readonly TimeSpan MultiSelectLongPressDelay = TimeSpan.FromMilliseconds(600);
    private HistoryRecordVM? selectedItem;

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

    private int SelectedIndex
    {
        get => SelectedItem is { } record ? HistoryItems.IndexOf(record) : -1;
        set => SelectedItem = value >= 0 && value < HistoryItems.Count ? HistoryItems[value] : null;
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

    private void InitializeSelection()
    {
        allHistoryItems.CollectionChanged += OnHistoryItemsCollectionChanged;
        selectionSummaryRefreshTask = new(
            (_, latest) => latest,
            QuerySelectionCountsAsync,
            ex => logger.WriteAsync("Failed to refresh history selection summary:", ex.Message));
    }

    private async void OnHistoryItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move)
            return;

        OnPropertyChanged(nameof(IsEmpty));
        selectedHistoryRecords.OnRowsChanged(e);
        if (e.Action == NotifyCollectionChangedAction.Reset)
            ClearSelectedItem();

        // Paging changes which instances are visible, never the database-wide counts.
        if (SelectedFilter == HistoryFilterType.Transferring)
            RequestSelectionSummaryRefresh();

        if (e.Action != NotifyCollectionChangedAction.Add || HistoryItems.Count != 1)
            return;

        // Wait for the list control to consume the first row before setting its selection.
        await Task.Yield();
        if (!IsMultiSelecting && SelectedItem is null && HistoryItems.Count > 0)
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

        var rangeSelected = shiftPressed && selectedHistoryRecords.TrySelectRange(HistoryItems, record);
        if (!rangeSelected && initial?.Key != record.Key)
            selectedHistoryRecords.Toggle(record);
        SelectionChanged();
    }

    /// <summary>Sets the preview and keyboard focus to one visible history record.</summary>
    public bool SelectSingleRecord(HistoryRecordVM record)
    {
        var index = HistoryItems.IndexOf(record);
        if (index < 0)
            return false;

        SelectedItem = HistoryItems[index];
        return true;
    }

    private HistoryRecordVM? PrepareSelectionForRecordRemoval(HistoryRecordVM removedRecord)
    {
        if (!ReferenceEquals(SelectedItem, removedRecord))
            return null;

        var index = HistoryItems.IndexOf(removedRecord);
        ClearSelectedItem();
        if (IsMultiSelecting || index < 0)
            return null;
        if (index + 1 < HistoryItems.Count)
            return HistoryItems[index + 1];
        return index > 0 ? HistoryItems[index - 1] : null;
    }

    private void ClearSelectedItem() => SelectedItem = null;

    [RelayCommand]
    public Task DeleteItem(HistoryRecordVM record) => historyManager.DeleteHistory(record.ToHistoryRecord());

    [RelayCommand]
    public void EnterMultiSelect(HistoryRecordVM record)
    {
        IsMultiSelecting = true;
        selectedHistoryRecords.Select(record);
        SelectionChanged();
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
            await _threadDispatcher.RunOnMainThreadAsync(() =>
            {
                if (!token.IsCancellationRequested && !IsMultiSelecting
                    && HistoryItems.Contains(record, ReferenceEqualityComparer.Instance))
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
        SelectionChanged();
    }

    public async Task SetCurrentFilterSelectionAsync(bool select)
    {
        var request = ++filterSelectionRequest;
        if (!select && !HasSelectedRecords)
            return;

        var version = summaryVersion;
        var matches = SelectedFilter == HistoryFilterType.Transferring
            ? HistoryItems.Select(record => new HistorySelectionEntry(record.Key, record.Stared)).ToList()
            : await historyManager.GetHistorySelectionAsync(BuildQueryParameters(), SortByLastAccessed);
        if (request != filterSelectionRequest)
            return;

        selectedHistoryRecords.SetFilterSelection(matches, select, HistoryItems);
        PublishSelectionTotals();
        if (version != summaryVersion)
        {
            // The filter or the data changed while reading the original command's targets.
            await RefreshSelectionSummaryAsync();
            return;
        }

        // This query covered the entire filter. Reuse its result instead of counting it again.
        summaryVersion++;
        SetFilterCounts(matches.Count, select ? matches.Count : 0);
    }

    [RelayCommand]
    public void ExitMultiSelect()
    {
        selectedHistoryRecords.Clear();
        IsMultiSelecting = false;
        SelectionChanged();
    }

    [RelayCommand]
    private Task ToggleCurrentFilterSelectionAsync() => SetCurrentFilterSelectionAsync(IsCurrentFilterFullySelected != true);

    [RelayCommand(CanExecute = nameof(HasSelectedRecords))]
    private async Task ConfirmDeleteSelectedAsync()
    {
        if (!HasSelectedRecords)
            return;

        var keys = selectedHistoryRecords.Keys.ToArray();
        var dialog = _serviceProvider.GetRequiredKeyedService<IMainWindowDialog>("HistoryWindow");
        if (!await dialog.ShowConfirmationAsync(
                Strings.HistoryMultiSelectDelete, string.Format(Strings.HistoryMultiSelectDeleteConfirmMessage, keys.Length)))
            return;

        try
        {
            await Operations.RunAsync("delete selected history records", async token =>
            {
                foreach (var key in keys)
                {
                    var record = await historyManager.GetHistoryRecord(key.Hash, key.Type, token);
                    if (record is not null)
                        await historyManager.DeleteHistory(record, token);
                    selectedHistoryRecords.Remove(key);
                }
            });
        }
        finally
        {
            selectedHistoryRecords.RefreshVisible(HistoryItems);
            SelectionChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRecords))]
    private async Task ConfirmToggleSelectedStarredAsync()
    {
        if (!HasSelectedRecords)
            return;

        var keys = selectedHistoryRecords.Keys.ToArray();
        var isUnstar = AreSelectedRecordsStarred;
        var dialog = _serviceProvider.GetRequiredKeyedService<IMainWindowDialog>("HistoryWindow");
        var message = isUnstar ? Strings.HistoryMultiSelectUnstarConfirmMessage : Strings.HistoryMultiSelectStarConfirmMessage;
        if (!await dialog.ShowConfirmationAsync(SelectionStarLabel, string.Format(message, keys.Length)))
            return;

        await historyManager.SetStarredAsync(keys, !isUnstar);
        foreach (var key in keys)
            selectedHistoryRecords.UpdateStarred(key, !isUnstar);
        SelectedStarredHistoryCount = selectedHistoryRecords.StarredCount;
        if (IsStarredScopeActive)
            RequestSelectionSummaryRefresh();
    }

    private void ApplySelectionToRecord(HistoryRecordVM record)
    {
        selectedHistoryRecords.UpdateStarred(record.Key, record.Stared);
        SelectedStarredHistoryCount = selectedHistoryRecords.StarredCount;
    }

    private void ApplyHistoryRecordRemoval(HistoryRecord record)
    {
        var key = HistoryRecordKey.From(record);
        selectedHistoryRecords.Remove(key);
        if (allHistoryItems.FirstOrDefault(item => item.Key == key) is { } visibleRecord)
            RemoveVisibleRecord(visibleRecord);
        SelectionChanged();
    }

    private void PublishSelectionTotals()
    {
        SelectedHistoryCount = selectedHistoryRecords.Keys.Count;
        SelectedStarredHistoryCount = selectedHistoryRecords.StarredCount;
    }

    private void SelectionChanged()
    {
        filterSelectionRequest++;
        PublishSelectionTotals();
        RequestSelectionSummaryRefresh();
    }

    private void RequestSelectionSummaryRefresh() => _ = RefreshSelectionSummaryAsync();

    internal Task RefreshSelectionSummaryAsync()
    {
        var version = ++summaryVersion;
        if (!HasSelectedRecords)
            SetFilterCounts(0, 0);
        else if (SelectedFilter == HistoryFilterType.Transferring)
            SetFilterCounts(HistoryItems.Count, HistoryItems.Count(selectedHistoryRecords.Contains));
        else
            return selectionSummaryRefreshTask.RunAsync(version);
        return Task.CompletedTask;
    }

    private async Task QuerySelectionCountsAsync(int version, CancellationToken token)
    {
        // Coalescing limits pending work. A running query can still finish after a filter change or exit.
        if (version != summaryVersion)
            return;
        var (total, selected) = await historyManager.GetHistorySelectionCountsAsync(
            BuildQueryParameters(), selectedHistoryRecords.Keys.ToArray(), token);
        if (version == summaryVersion)
            SetFilterCounts(total, selected);
    }

    private void SetFilterCounts(int total, int selected)
    {
        SelectedInCurrentFilterCount = selected;
        IsCurrentFilterFullySelected = selected == 0 ? false : selected == total ? true : null;
    }
}
