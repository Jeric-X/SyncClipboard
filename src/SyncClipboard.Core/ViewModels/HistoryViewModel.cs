using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using ObservableCollections;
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
using ElapsedEventArgs = System.Timers.ElapsedEventArgs;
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
    private IOfficialSyncServer? historySyncServer;

    [ObservableProperty]
    private bool _enableSyncHistory;

    private readonly HistoryTransferQueue _transferQueue;
    private readonly IThreadDispatcher _threadDispatcher;
    private readonly Timer _relativeTimeTimer;

    private HistoryOperationRunner? operations;
    private HistoryOperationRunner Operations => operations ??= new(logger);
    private readonly HistoryRecordActions actions;
    public HistoryWindowPlacement Placement { get; }

    private HistoryClipboard? clipboard;
    private HistoryClipboard Clipboard => clipboard ??= new(window, runtimeConfig, historyManager, localClipboardSetter,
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
        ICaretPositionProvider caretPositionProvider,
        INativeWindowController foregroundWindowInfoProvider,
        IMousePositionProvider mousePositionProvider,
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
        _historyService.SyncingChanged += OnSyncingChanged;
        isSyncing = _historyService.IsSyncing;
        this._foregroundWindowTrackingService = foregroundWindowTrackingService;
        this._serviceProvider = serviceProvider;

        Placement = new(runtimeConfig, serviceProvider, caretPositionProvider, foregroundWindowInfoProvider, mousePositionProvider);
        actions = new(historyManager, profileActionBuilder, localClipboardSetter, profileEnv, serviceProvider,
            logger, Operations, ShowWindowToastInfo);

        historyManager.HistoryRemoved += RemoveRecordShortcut;

        var currentServer = remoteServerFactory.Current;
        _enableSyncHistory = runtimeConfig.GetConfig<RuntimeHistoryConfig>().EnableSyncHistory;
        historySyncServer = _enableSyncHistory ? currentServer as IOfficialSyncServer : null;

        runtimeConfig.ListenConfig<RuntimeHistoryConfig>(OnHistoryConfigChanged);

        viewController = allHistoryItems.CreateView(x => x);
        HistoryItems = viewController.ToNotifyCollectionChanged();
        InitializeSelection();
        InitializeTagRefresh();
        ApplyFilter();

        _relativeTimeTimer = new Timer(60000); // 1分钟
        _relativeTimeTimer.Elapsed += OnRelativeTimeTimerElapsed;
        _relativeTimeTimer.AutoReset = true;
        _relativeTimeTimer.Start();
    }

    private void OnHistoryConfigChanged(RuntimeHistoryConfig cfg)
    {
        _ = _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            var newEnable = cfg.EnableSyncHistory;
            if (newEnable == EnableSyncHistory)
                return;

            EnableSyncHistory = newEnable;
            if (EnableSyncHistory)
            {
                historySyncServer = remoteServerFactory.Current as IOfficialSyncServer;
                _ = Reload();
            }
            else
            {
                historySyncServer = null;
            }
        });
    }

    public INotifyCollectionChangedSynchronizedViewList<HistoryRecordVM> HistoryItems { get; }
    private readonly ISynchronizedView<HistoryRecordVM, HistoryRecordVM> viewController;
    private readonly ObservableList<HistoryRecordVM> allHistoryItems = [];

    private const int InitialPageSize = 20;
    private const int MorePageSize = 20;
    private HistoryPages? pages;
    private HistoryPages Pages => pages ??= new(allHistoryItems);
    private readonly SingletonTask _loader = new SingletonTask();
    private int pendingReloads;

    [ObservableProperty]
    private bool serverConnected = true;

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

    private double _lastOffsetY = 0;
    private double _lastViewportHeight = 0;
    private double _lastExtentHeight = 0;

    public void SetScrollViewMetrics(double offsetY, double viewportHeight, double extentHeight)
    {
        _lastOffsetY = offsetY;
        _lastViewportHeight = viewportHeight;
        _lastExtentHeight = extentHeight;
    }

    private bool IsScrollViewerEnabled()
    {
        return _lastViewportHeight > 0 && _lastExtentHeight > _lastViewportHeight + 0.1;
    }

    public async Task NotifyScrollPositionAsync(double offsetY, double viewportHeight, double extentHeight)
    {
        SetScrollViewMetrics(offsetY, viewportHeight, extentHeight);
        if (Pages.End)
            return;
        if (viewportHeight <= 0 || extentHeight <= 0)
            return;

        if (IsScrollViewerEnabled() && offsetY + viewportHeight < 0.8 * extentHeight)
            return;

        if (SelectedFilter == HistoryFilterType.Transferring)
            return;

        await _loader.Run(token => LoadPagesAsync(MorePageSize, token), cancelPrevious: false);
    }

    private async Task LoadPagesAsync(int size, CancellationToken token)
    {
        if (window is null)
            return;

        try
        {
            await DoLoadPageAsync(size, token);
            while (!Pages.End && !token.IsCancellationRequested)
            {
                if (!window.GetScrollViewMetrics(out var offsetY, out var viewportHeight, out var extentHeight)
                    || viewportHeight <= 0)
                {
                    break;
                }

                SetScrollViewMetrics(offsetY, viewportHeight, extentHeight);
                if (extentHeight > viewportHeight)
                    break;

                await DoLoadPageAsync(size, token);
                await Task.Delay(10, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await logger.WriteAsync("Failed to load more history:", ex.Message);
        }
    }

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

    public bool IsEmpty => !IsLoading && HistoryItemCount == 0;

    [RelayCommand]
    public async Task Refresh()
    {
        IsRefreshing = true;
        using var guard = new ScopeGuard(() => IsRefreshing = false);
        await RefreshTagOptionsAsync();
        await Reload();
        _ = _historyService.SyncAllAsync();
    }

    private async Task Reload()
    {
        Interlocked.Increment(ref pendingReloads);
        numberedQuickActionRecords = null;
        ClearVisibleHints();
        try
        {
            await _loader.Run(async token =>
            {
                StopTransferUpdates();
                ClearSelectedItem();
                Pages.Reset();
                _lastViewportHeight = 0;
                _lastExtentHeight = 0;
                window?.ScrollToTop();

                if (window is null)
                    return;

                var transfersOnly = SelectedFilter == HistoryFilterType.Transferring;
                await StartTransferUpdatesAsync(transfersOnly, token);
                if (transfersOnly)
                    return;

                await LoadPagesAsync(InitialPageSize, token);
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

    [RelayCommand]
    public void ScrollToTop()
    {
        if (HistoryItems.Any())
        {
            SelectedIndex = 0;
            window?.ScrollToSelectedItem();
        }
    }

    private void ScrollToBottom()
    {
        if (HistoryItems.Any())
        {
            SelectedIndex = ((IList<HistoryRecordVM>)HistoryItems).Count - 1;
            window?.ScrollToSelectedItem();
        }
    }

    public async Task Init(IHistoryWindow window)
    {
        this.window = window;
        HistoryItems.CollectionChanged -= OnHistoryItemsCollectionChanged;
        HistoryItems.CollectionChanged += OnHistoryItemsCollectionChanged;
        if (!OperatingSystem.IsLinux())
        {
            _foregroundWindowTrackingService.SetHistoryWindow(window.GetNativeWindowInfo());
        }
        historyManager.HistoryAdded += RecordEntityUpdated;
        historyManager.HistoryUpdated += RecordEntityUpdated;
        historyManager.HistoryRemoved += OnHistoryRemoved;

        await RefreshTagOptionsAsync();
        await Reload();

        remoteServerFactory.CurrentServerChanged += OnCurrentServerChanged;
    }

    private async void RecordEntityUpdated(HistoryRecord record)
    {
        _ = RefreshTagOptionsAsync();
        var newRecordVM = new HistoryRecordVM(record) { SortByLastAccessed = SortByLastAccessed };
        await _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            InitVMTransferStatus(newRecordVM);
            RecordUpdated(newRecordVM);
            RefreshSelectionSummaryForUpdatedRecord(newRecordVM);
            if (SelectedFilter != HistoryFilterType.Transferring
                && (SelectedFilter is HistoryFilterType.Custom or HistoryFilterType.Link || SelectedTags.Length != 0 || !string.IsNullOrEmpty(SearchText)))
                RequestSelectionSummaryRefresh(SelectionSummaryPart.Counts);
        });
    }

    private void OnHistoryRemoved(HistoryRecord record)
    {
        _ = RefreshTagOptionsAsync();
        _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            ApplyHistoryRecordRemoval(record);
        });
    }

    private void OnCurrentServerChanged(object? sender, EventArgs e)
    {
        _threadDispatcher.RunOnMainThreadAsync(() => OnRemoteServerChanged());
    }

    private void UpdateTransferingRecord(HistoryRecordVM newRecord)
    {
        var oldRecord = allHistoryItems.FirstOrDefault(r => r == newRecord);
        if (oldRecord != null)
        {
            oldRecord.Update(newRecord);
            return;
        }
    }

    private void RecordUpdated(HistoryRecordVM newRecord)
    {
        ApplySelectionToRecord(newRecord);
        if (SelectedFilter == HistoryFilterType.Transferring)
        {
            UpdateTransferingRecord(newRecord);
            return;
        }

        var oldRecord = allHistoryItems.FirstOrDefault(r => r == newRecord);
        bool isMatchDbFilter = IsMatchDbFilter(newRecord);

        if (oldRecord != null)
        {
            if (IsStarredScopeActive
                && !newRecord.Stared
                && IsMatchDbFilter(newRecord, ignoreStarredFilter: true)
                && IsMatchUiFilter(newRecord))
            {
                oldRecord.Update(newRecord);
                return;
            }

            if (!isMatchDbFilter)
            {
                RemoveInsert(oldRecord, null);
                return;
            }
            bool isShownInUI = IsMatchUiFilter(newRecord);
            bool oldisShownInUI = IsMatchUiFilter(oldRecord);
            if (oldisShownInUI != isShownInUI)
            {
                RemoveInsert(oldRecord, newRecord);
                return;
            }

            // 检查记录的排序位置是否改变
            var currentIndex = allHistoryItems.IndexOf(oldRecord);
            if (currentIndex >= 0 && Pages.HasMoved(newRecord, currentIndex, SortByLastAccessed))
            {
                // 位置改变，先删除后重新插入
                RemoveInsert(oldRecord, newRecord);
                return;
            }

            oldRecord.Update(newRecord);
            return;
        }

        if (!isMatchDbFilter)
        {
            return;
        }
        Pages.Insert(newRecord, SortByLastAccessed);
    }

    private void RemoveInsert(HistoryRecordVM oldR, HistoryRecordVM? newR)
    {
        try
        {
            var wasPreviewedInMultiSelect = IsMultiSelecting && ReferenceEquals(SelectedItem, oldR);
            var selectionAfterReplacement = PrepareSelectionForRecordRemoval(oldR);
            if (wasPreviewedInMultiSelect)
                selectionAfterReplacement = newR;
            ClearVisibleRecordSelection(oldR);
            allHistoryItems.Remove(oldR);
            if (newR != null)
                Pages.Insert(newR, SortByLastAccessed);
            if (selectionAfterReplacement is not null)
                SelectSingleRecord(selectionAfterReplacement);
        }
        catch
        {
            _ = Reload();
        }
    }

    public async Task SetTitleAsync(HistoryRecordKey key, string title)
    {
        await historyManager.SetTitleAsync(key, title);
        if (await historyManager.GetSyncSnapshotAsync(key) is not { IsDeleted: false })
            throw new InvalidOperationException(I18n.Strings.HistoryExportRemoved);
    }

    private void OnRemoteServerChanged()
    {
        var currentServer = remoteServerFactory.Current;
        historySyncServer = EnableSyncHistory ? currentServer as IOfficialSyncServer : null;
        _ = Reload();
    }

    private async Task DoLoadPageAsync(int size, CancellationToken token)
    {
        if (SelectedFilter == HistoryFilterType.Transferring || Pages.End)
            return;

        IsLoadingLocal = true;
        using var guard = new ScopeGuard(() => IsLoadingLocal = false);
        await Pages.LoadAsync(historyManager, BuildQueryParameters(), SortByLastAccessed, size,
            InitVMTransferStatus, RecordUpdated, token);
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

    private void OnRelativeTimeTimerElapsed(object? sender, ElapsedEventArgs e)
    {
        UpdateAllRelativeTimes();
    }

    private void ShowWindowToastInfo(string message)
    {
        InfoBarMessage = message;
        ShowInfoBar = true;

        infoBarCancellationSource?.Cancel();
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
