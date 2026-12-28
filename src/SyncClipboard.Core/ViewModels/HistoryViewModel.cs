using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.UserServices;
using SyncClipboard.Core.UserServices.ClipboardService;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Utilities.Keyboard;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels.Sub;
using Timer = System.Timers.Timer;

namespace SyncClipboard.Core.ViewModels;

public partial class HistoryViewModel : ObservableObject
{
    private IHistoryWindow window = null!;
    private bool _hasShownWindow;

    [ObservableProperty]
    private bool showInfoBar = false;

    [ObservableProperty]
    private string infoBarMessage = string.Empty;

    private CancellationTokenSource? infoBarCancellationSource;

    private readonly HistoryManager historyManager;
    private readonly VirtualKeyboard keyboard;
    private readonly ConfigBase runtimeConfig;
    private readonly ConfigManager _configManager;
    private readonly ILogger logger;
    private readonly LocalClipboardSetter localClipboardSetter;
    private readonly RemoteClipboardServerFactory remoteServerFactory;
    private readonly HistoryService _historyService;
    private readonly IServiceProvider _serviceProvider;
    private readonly ForegroundWindowTrackingService _foregroundWindowTrackingService;
    [ObservableProperty]
    private bool enableSyncHistory;
    private bool CanTransfer => EnableSyncHistory && remoteServerFactory.Current is IOfficialSyncServer;

    private readonly HistoryTransferQueue _transferQueue;
    private readonly IThreadDispatcher _threadDispatcher;
    private readonly Timer _relativeTimeTimer = new(TimeSpan.FromMinutes(1));

    private readonly HistoryOperationRunner Operations;
    private readonly HistoryRecordActions actions;
    public HistoryWindowPlacement Placement { get; }

    public HistoryDialogs CreateDialogs(IMainWindowDialog messages, Action restoreFocus) =>
        new(this, historyManager, messages, restoreFocus);

    private HistoryClipboard? clipboard;
    private HistoryClipboard Clipboard => clipboard ??= new(window, runtimeConfig, actions, localClipboardSetter,
        keyboard, _foregroundWindowTrackingService, Operations, logger, ScrollToTop, ShowWindowToastInfo);

    public Task HandleCopyButtonAsync(HistoryRecordVM record, bool paste, Hotkey? shortcut = null) =>
        Clipboard.CopyAsync(record, paste, shortcut);

    public Task HandleRecommendedActionAsync(HistoryRecordVM record) => actions.HandleRecommendedActionAsync(record);
    public Task<List<MenuItem>> BuildActionsAsync(HistoryRecordVM record) => actions.BuildActionsAsync(record);
    public Task MarkLocalFileMissingAsync(HistoryRecordVM record) => actions.MarkLocalFileMissingAsync(record);
    public Task<bool> FillDragPackage(object package, HistoryRecordVM record) => actions.FillDragPackage(package, record);

    public HistoryViewModel(
        HistoryManager historyManager,
        VirtualKeyboard keyboard,
        [FromKeyedServices(Env.RuntimeConfigName)] ConfigBase runtimeConfig,
        ConfigManager configManager,
        ILogger logger,
        LocalClipboardSetter localClipboardSetter,
        ProfileActionBuilder profileActionBuilder,
        RemoteClipboardServerFactory remoteServerFactory,
        IProfileEnv profileEnv,
        HistoryService historyService,
        HistoryTransferQueue transferQueue,
        IThreadDispatcher threadDispatcher,
        HistoryWindowPlacement placement,
        ForegroundWindowTrackingService foregroundWindowTrackingService,
        IServiceProvider serviceProvider)
    {
        this.historyManager = historyManager;
        this.keyboard = keyboard;
        this.runtimeConfig = runtimeConfig;
        this._configManager = configManager;
        this.logger = logger;
        this.localClipboardSetter = localClipboardSetter;
        this.remoteServerFactory = remoteServerFactory;
        this._historyService = historyService;
        this._transferQueue = transferQueue;
        this._threadDispatcher = threadDispatcher;
        this._foregroundWindowTrackingService = foregroundWindowTrackingService;
        this._serviceProvider = serviceProvider;

        Placement = placement;
        Operations = new(logger);
        actions = new(historyManager, profileActionBuilder, localClipboardSetter, profileEnv, serviceProvider,
            logger, Operations, ShowWindowToastInfo);

        HistoryItems = new(allHistoryItems);
        InitializeSelection();
        InitializeTagRefresh();
    }

    private void OnHistoryConfigChanged(RuntimeHistoryConfig cfg)
    {
        _ = _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            if (EnableSyncHistory == cfg.EnableSyncHistory)
                return;

            EnableSyncHistory = cfg.EnableSyncHistory;
            if (EnableSyncHistory)
                _ = Reload();
        });
    }

    private readonly ObservableCollection<HistoryRecordVM> allHistoryItems = [];
    public ReadOnlyObservableCollection<HistoryRecordVM> HistoryItems { get; }
    private HistoryPages? pages;
    private readonly SingletonTask _loader = new();
    private int pendingReloads;

    [RelayCommand]
    public Task ChangeStarStatus(HistoryRecordVM record)
    {
        var entity = record.ToHistoryRecord();
        entity.Stared = !record.Stared;
        return historyManager.UpdateHistoryProperty(entity);
    }

    [RelayCommand]
    public Task ChangePinStatus(HistoryRecordVM record)
    {
        var entity = record.ToHistoryRecord();
        entity.Pinned = !record.Pinned;
        return historyManager.UpdateHistoryProperty(entity);
    }

    public Task NotifyScrollPositionAsync(double offsetY, double viewportHeight, double extentHeight)
    {
        if (pages is null or { End: true } || viewportHeight <= 0 || offsetY + viewportHeight < 0.8 * extentHeight)
            return Task.CompletedTask;

        return _loader.Run(LoadPagesAsync, cancelPrevious: false);
    }

    internal async Task LoadPagesAsync(CancellationToken token)
    {
        if (window is null || SelectedFilter == HistoryFilterType.Transferring)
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

    private bool NeedsMoreRows() => allHistoryItems.Count == 0
        || window.GetScrollViewMetrics(out _, out var viewport, out var extent) && viewport > 0 && extent <= viewport;

    private void OnSyncingChanged() =>
        _ = _threadDispatcher.RunOnMainThreadAsync(() => IsSyncing = _historyService.IsSyncing);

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

    public bool IsEmpty => !IsLoading && allHistoryItems.Count == 0;

    [RelayCommand]
    public async Task Refresh()
    {
        IsRefreshing = true;
        using var guard = new ScopeGuard(() => IsRefreshing = false);
        await RefreshTagOptionsAsync();
        await Reload();
        _ = _historyService.SyncAllAsync();
    }

    internal async Task Reload()
    {
        RequestSelectionSummaryRefresh();
        Interlocked.Increment(ref pendingReloads);
        numberedQuickActionRecords = null;
        ClearVisibleHints();
        try
        {
            await _loader.Run(async token =>
            {
                StopTransferUpdates();
                ClearSelectedItem();
                pages = null;
                foreach (var row in allHistoryItems)
                    row.DetachProgress();
                allHistoryItems.Clear();
                window?.ScrollToTop();

                if (window is null)
                    return;

                var transfersOnly = SelectedFilter == HistoryFilterType.Transferring;
                await StartTransferUpdatesAsync(transfersOnly, token);
                if (!transfersOnly)
                    await LoadPagesAsync(token);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await logger.WriteAsync("Failed to reload history:", ex.ToString()).ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.Decrement(ref pendingReloads) == 0 && ShowingQuickActionHints)
                await _threadDispatcher.RunOnMainThreadAsync(RefreshQuickActionHints).ConfigureAwait(false);
        }
    }

    public void ViewImage(HistoryRecordVM record)
    {
        if (record.FilePath.Length == 0 || !File.Exists(record.FilePath[0]))
        {
            return;
        }
        _remainWindowForViewDetail = true;
        Sys.OpenWithDefaultApp(record.FilePath[0]);
    }

    public async Task Init(IHistoryWindow window)
    {
        if (this.window is not null)
            return;

        this.window = window;
        if (!OperatingSystem.IsLinux())
            _foregroundWindowTrackingService.SetHistoryWindow(window.GetNativeWindowInfo());

        EnableSyncHistory = runtimeConfig.GetListenConfig<RuntimeHistoryConfig>(OnHistoryConfigChanged).EnableSyncHistory;
        _historyService.SyncingChanged += OnSyncingChanged;
        IsSyncing = _historyService.IsSyncing;
        historyManager.HistoryRemoved += RemoveRecordShortcut;
        historyManager.HistoryAdded += RecordEntityUpdated;
        historyManager.HistoryUpdated += RecordEntityUpdated;
        historyManager.HistoryRemoved += OnHistoryRemoved;
        remoteServerFactory.CurrentServerChanged += OnCurrentServerChanged;
        _relativeTimeTimer.Elapsed += (_, _) => UpdateAllRelativeTimes();
        _relativeTimeTimer.Start();

        await RefreshTagOptionsAsync();
        await Reload();
    }

    private void OnCurrentServerChanged(object? sender, EventArgs e) =>
        _ = _threadDispatcher.RunOnMainThreadAsync(Reload);

    internal void RecordEntityUpdated(HistoryRecord record)
    {
        if (record.IsDeleted)
        {
            OnHistoryRemoved(record);
            return;
        }

        _ = RefreshTagOptionsAsync();
        _ = _threadDispatcher.RunOnMainThreadAsync(() => RecordUpdated(new HistoryRecordVM(record)));
    }

    internal void RecordUpdated(HistoryRecordVM row)
    {
        ApplySelectionToRecord(row);
        if (SelectedFilter == HistoryFilterType.Transferring)
            allHistoryItems.FirstOrDefault(item => item == row)?.Update(row);
        else
            pages?.Update(row);
        RequestSelectionSummaryRefresh();
    }

    internal void OnHistoryRemoved(HistoryRecord record)
    {
        _ = RefreshTagOptionsAsync();
        _ = _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            pages?.MarkDeleted(HistoryRecordKey.From(record));
            ApplyHistoryRecordRemoval(record);
        });
    }

    private void InitializeRow(HistoryRecordVM row)
    {
        ApplySelectionToRecord(row);
        InitVMTransferStatus(row);
    }

    private void RemoveVisibleRecord(HistoryRecordVM row)
    {
        var next = PrepareSelectionForRecordRemoval(row);
        row.DetachProgress();
        allHistoryItems.Remove(row);
        if (next is not null)
            SelectSingleRecord(next);
        if (allHistoryItems.Count == 0 && pages is { End: false })
            _ = _loader.Run(LoadPagesAsync, cancelPrevious: false);
    }

    public async Task SetTitleAsync(HistoryRecordKey key, string title)
    {
        await historyManager.SetTitleAsync(key, title);
        if (await historyManager.GetSyncSnapshotAsync(key) is not { IsDeleted: false })
            throw new InvalidOperationException(I18n.Strings.HistoryExportRemoved);
    }

    [RelayCommand]
    private Task ShowOperationInstructionsAsync()
    {
        var dialog = _serviceProvider.GetRequiredKeyedService<IMainWindowDialog>("HistoryWindow");
        var message = HistoryShortcutDescriptions.BuildInstructions(_configManager.GetConfig<HistoryShortcutConfig>());
        return dialog.ShowMessageAsync(I18n.Strings.HistoryWindowOperations, message);
    }

    private void UpdateAllRelativeTimes()
    {
        _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            foreach (var item in allHistoryItems)
            {
                item.UpdateRelativeTime();
            }
        });
    }

    private void ShowWindowToastInfo(string message)
    {
        InfoBarMessage = message;
        ShowInfoBar = true;

        infoBarCancellationSource?.Cancel();
        infoBarCancellationSource?.Dispose();
        infoBarCancellationSource = new CancellationTokenSource();
        _ = HideInfoBarAfterDelayAsync(infoBarCancellationSource.Token);
    }

    private async Task HideInfoBarAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(4000, cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
            {
                ShowInfoBar = false;
            }
        }
        catch (OperationCanceledException)
        {
            // 任务被取消，这是预期的行为
        }
    }
}
