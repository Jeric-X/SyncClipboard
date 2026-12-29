using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.UserServices.ClipboardService;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.ObjectModel;
using Timer = System.Timers.Timer;

namespace SyncClipboard.Core.ViewModels;

/// <summary>Serializes query changes, paging and live updates for the history window.</summary>
public sealed partial class HistoryBrowserViewModel : ObservableObject, IDisposable
{
    private readonly HistoryManager historyManager;
    private readonly HistoryService historyService;
    private readonly IThreadDispatcher dispatcher;
    private readonly ILogger logger;
    private readonly HistoryRows rows;
    private readonly Timer relativeTimeTimer = new(TimeSpan.FromMinutes(1));
    private HistoryPages? pages;
    private HistoryTransferFeed? transferFeed;
    private int pendingReloads;
    private IHistoryWindow? window;

    public HistoryBrowserViewModel(HistoryFiltersViewModel filters, HistorySelectionViewModel selection,
        HistoryTransfersViewModel transfers, HistoryRows rows, HistoryManager historyManager, HistoryService historyService,
        IThreadDispatcher dispatcher, ILogger logger)
    {
        Filters = filters;
        Selection = selection;
        Transfers = transfers;
        this.rows = rows;
        this.historyManager = historyManager;
        this.historyService = historyService;
        this.dispatcher = dispatcher;
        this.logger = logger;

        Filters.QueryChanged += OnQueryChanged;
        Transfers.SourceChanged += OnQueryChanged;
        rows.Mutable.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));
    }

    public HistoryFiltersViewModel Filters { get; }
    public HistorySelectionViewModel Selection { get; }
    public HistoryTransfersViewModel Transfers { get; }
    public ReadOnlyObservableCollection<HistoryRecordVM> HistoryItems => rows.Items;
    internal SingletonTask Loader { get; } = new();
    internal bool IsReloading => Volatile.Read(ref pendingReloads) > 0;
    internal event Action? ReloadStarted;
    internal event Action? ReloadFinished;
    internal event Action<HistoryRecordKey>? RecordRemoved;

    internal void Attach(IHistoryWindow window) => this.window = window;

    internal async Task StartAsync()
    {
        Transfers.Start();
        historyService.SyncingChanged += OnSyncingChanged;
        IsSyncing = historyService.IsSyncing;
        historyManager.HistoryAdded += RecordEntityUpdated;
        historyManager.HistoryUpdated += RecordEntityUpdated;
        historyManager.HistoryRemoved += OnHistoryRemoved;
        relativeTimeTimer.Elapsed += (_, _) => UpdateAllRelativeTimes();
        relativeTimeTimer.Start();
        await Filters.RefreshTagOptionsAsync();
        await Reload();
    }

    public void Dispose()
    {
        window = null;
        pages = null;
        Filters.QueryChanged -= OnQueryChanged;
        Transfers.SourceChanged -= OnQueryChanged;
        historyService.SyncingChanged -= OnSyncingChanged;
        historyManager.HistoryAdded -= RecordEntityUpdated;
        historyManager.HistoryUpdated -= RecordEntityUpdated;
        historyManager.HistoryRemoved -= OnHistoryRemoved;
        relativeTimeTimer.Dispose();
        Loader.Cancel();
        StopTransferUpdates();
        foreach (var row in rows.Items)
            row.DetachProgress();
    }

    private void OnQueryChanged() => _ = Reload();

    private HistoryPages CreatePages()
    {
        var (query, byAccess) = Filters.Snapshot();
        return new(rows.Mutable, query, byAccess, InitializeRow, RemoveVisibleRecord);
    }

    public Task NotifyScrollPositionAsync(double offsetY, double viewportHeight, double extentHeight)
    {
        if (pages is null or { End: true } || !NeedsPage(offsetY, viewportHeight, extentHeight, scrolling: true))
            return Task.CompletedTask;

        return Loader.Run(LoadPagesAsync, cancelPrevious: false);
    }

    internal async Task LoadPagesAsync(CancellationToken token)
    {
        if (window is null || Filters.SelectedFilter == HistoryFilterType.Transferring)
            return;

        var result = pages ??= CreatePages();
        IsLoadingLocal = true;
        using var guard = new ScopeGuard(() => IsLoadingLocal = false);
        try
        {
            await result.LoadAsync(historyManager, token);
            while (!result.End && NeedsMoreRows())
            {
                // Let the view lay out newly realized containers before measuring again.
                await Task.Delay(10, token);
                await result.LoadAsync(historyManager, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await logger.WriteAsync("Failed to load more history:", ex.ToString());
        }
    }

    private bool NeedsMoreRows() => rows.Mutable.Count == 0
        || window is not null && window.GetScrollViewMetrics(out var offset, out var viewport, out var extent)
            && NeedsPage(offset, viewport, extent, scrolling: false);

    private bool NeedsPage(double offset, double viewport, double extent, bool scrolling)
    {
        if (viewport <= 0)
            return false;

        // A virtualized grid can request a precise item count even if the last row is incomplete.
        if (window?.GetPrefetchItemCount(offset, viewport) is int count)
            return rows.Mutable.Count < count;

        return scrolling ? offset + viewport >= 0.8 * extent : extent <= viewport;
    }

    private void OnSyncingChanged() => Post(() => IsSyncing = historyService.IsSyncing);

    private void Post(Action action) => _ = dispatcher.RunOnMainThreadAsync(() =>
    {
        if (window is not null)
            action();
    });

    public bool IsLoading => IsLoadingLocal || IsRefreshing || IsSyncing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading), nameof(IsEmpty))]
    private bool isSyncing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading), nameof(IsEmpty))]
    private bool isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading), nameof(IsEmpty))]
    private bool isLoadingLocal = false;

    public bool IsEmpty => !IsLoading && rows.Mutable.Count == 0;

    [RelayCommand]
    public async Task Refresh()
    {
        IsRefreshing = true;
        using var guard = new ScopeGuard(() => IsRefreshing = false);
        await Filters.RefreshTagOptionsAsync();
        await Reload();
        if (window is not null)
            _ = historyService.SyncAllAsync();
    }

    internal async Task Reload()
    {
        // Refresh and startup can outlive the window while waiting for tag counts.
        if (window is null)
            return;
        Selection.RequestSelectionSummaryRefresh();
        Interlocked.Increment(ref pendingReloads);
        try
        {
            ReloadStarted?.Invoke();
            await Loader.Run(ResetAsync);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await logger.WriteAsync("Failed to reload history:", ex.ToString());
        }
        finally
        {
            if (Interlocked.Decrement(ref pendingReloads) == 0 && window is not null)
                ReloadFinished?.Invoke();
        }
    }

    private async Task ResetAsync(CancellationToken token)
    {
        StopTransferUpdates();
        Selection.ClearSelectedItem();
        pages = null;
        rows.Clear();
        if (window is null)
            return;
        window.ScrollToTop();
        var transfersOnly = Filters.SelectedFilter == HistoryFilterType.Transferring;
        await StartTransferUpdatesAsync(transfersOnly, token);
        if (!transfersOnly)
            await LoadPagesAsync(token);
    }

    internal void RecordEntityUpdated(HistoryRecord record)
    {
        if (record.IsDeleted)
        {
            OnHistoryRemoved(record);
            return;
        }

        _ = Filters.RefreshTagOptionsAsync();
        Post(() => RecordUpdated(new HistoryRecordVM(record)));
    }

    internal void RecordUpdated(HistoryRecordVM row)
    {
        Selection.ApplySelectionToRecord(row);
        if (Filters.SelectedFilter == HistoryFilterType.Transferring)
            rows.Mutable.FirstOrDefault(item => item == row)?.Update(row);
        else
            pages?.Update(row);
        Selection.RequestSelectionSummaryRefresh();
    }

    internal void OnHistoryRemoved(HistoryRecord record)
    {
        _ = Filters.RefreshTagOptionsAsync();
        Post(() =>
        {
            var key = HistoryRecordKey.From(record);
            pages?.MarkDeleted(key);
            if (rows.Mutable.FirstOrDefault(item => item.Key == key) is { } visible)
                RemoveVisibleRecord(visible);
            Selection.RemoveKey(key);
            RecordRemoved?.Invoke(key);
        });
    }

    private void InitializeRow(HistoryRecordVM row)
    {
        Selection.ApplySelectionToRecord(row);
        Transfers.AttachProgress(row);
    }

    private void RemoveVisibleRecord(HistoryRecordVM row)
    {
        var next = Selection.PrepareSelectionForRecordRemoval(row);
        row.DetachProgress();
        rows.Mutable.Remove(row);
        if (next is not null)
            Selection.SelectSingleRecord(next);
        if (rows.Mutable.Count == 0 && pages is { End: false })
            _ = Loader.Run(LoadPagesAsync, cancelPrevious: false);
    }

    private void UpdateAllRelativeTimes() => Post(() =>
    {
        foreach (var item in rows.Items)
            item.UpdateRelativeTime();
    });

    internal void StopTransferUpdates()
    {
        transferFeed?.Dispose();
        transferFeed = null;
    }

    private async Task StartTransferUpdatesAsync(bool transfersOnly, CancellationToken token)
    {
        transferFeed = Transfers.CreateFeed(ApplyTransferAsync, logger);
        IsLoadingLocal = transfersOnly;
        try
        {
            await transferFeed.StartAsync(transfersOnly, token);
            Transfers.RefreshActiveCount();
        }
        catch
        {
            StopTransferUpdates();
            throw;
        }
        finally
        {
            IsLoadingLocal = false;
        }
    }

    internal async Task ApplyTransferAsync(TransferTask task, CancellationToken token)
    {
        Transfers.RefreshActiveCount();
        var row = rows.UpdateTransfer(task, out var key);
        if (Filters.SelectedFilter != HistoryFilterType.Transferring)
            return;
        if (row is not null)
        {
            if (!row.IsDownloading && !row.IsUploading)
                RemoveVisibleRecord(row);
            return;
        }

        if (!task.IsActive || key is not { } id)
            return;
        var record = await historyManager.GetHistoryRecord(id.Hash, id.Type, token)
            ?? await HistoryManager.ToRemoteHistoryRecord(task.Profile, token);
        token.ThrowIfCancellationRequested();
        if (!task.IsActive)
            return;

        row = new HistoryRecordVM(record) { SortByLastAccessed = Filters.SortByLastAccessed };
        row.UpdateFromTask(task);
        Selection.ApplySelectionToRecord(row);
        rows.Mutable.Add(row);
    }
}
