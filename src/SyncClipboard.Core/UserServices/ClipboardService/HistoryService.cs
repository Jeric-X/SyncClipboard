using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace SyncClipboard.Core.UserServices.ClipboardService;

public class HistoryService : ClipboardHander
{
    private IOfficialSyncServer? _historySyncServer;
    private IRemoteClipboardServer? _currentServer;
    private readonly SingletonTask _syncingTask;
    private DateTimeOffset? _lastSyncTime;
    private readonly HistoryManager historyManager;
    private readonly ConfigManager configManager;
    private readonly ConfigBase runTimeConfig;
    private readonly RemoteClipboardServerFactory remoteServerFactory;
    private readonly HistorySyncer historySyncer;
    private readonly HistorySyncSession syncSession;
    private readonly ITrayIcon trayIcon;
    private readonly HistoryTransferQueue historyTransferQueue;
    private HistoryConfig _historyConfig;
    private readonly Lock _syncStateLock = new();
    private bool _stopping;
    internal event Action? SyncingChanged;
    internal bool IsSyncing { get; private set; }

    protected override bool EnableToggleMenuItem => false;

    public HistoryService(
        [FromKeyedServices(Env.RuntimeConfigName)] ConfigBase runtimeConfig,
        HistoryManager historyManager,
        ConfigManager configManager,
        RemoteClipboardServerFactory remoteServerFactory,
        HistorySyncer historySyncer,
        ITrayIcon trayIcon,
        HistoryTransferQueue historyTransferQueue,
        HistorySyncSession syncSession)
    {
        this.runTimeConfig = runtimeConfig;
        this.historyManager = historyManager;
        this.configManager = configManager;
        this.remoteServerFactory = remoteServerFactory;
        this.historySyncer = historySyncer;
        this.trayIcon = trayIcon;
        this.historyTransferQueue = historyTransferQueue;
        this.syncSession = syncSession;
        _historyConfig = configManager.GetConfig<HistoryConfig>();
        configManager.ListenConfig<HistoryConfig>(OnHistoryConfigChanged);
        _syncingTask = new SingletonTask(SyncTaskImpl);
    }

    public override string SERVICE_NAME => I18n.Strings.ClipboardHistory;

    public override string LOG_TAG => "History";
    protected override bool SwitchOn
    {
        get => configManager.GetConfig<HistoryConfig>().EnableHistory;
        set => configManager.SetConfig(configManager.GetConfig<HistoryConfig>() with { EnableHistory = value });
    }

    protected override void StartService()
    {
        lock (_syncStateLock)
        {
            _stopping = false;
        }
        base.StartService();
        remoteServerFactory.CurrentServerChanged += OnServerChanged;
        OnServerChanged(null, EventArgs.Empty);
    }

    protected override async Task StopSerivceAsync()
    {
        Task syncingStopped;
        lock (_syncStateLock)
        {
            _stopping = true;
            syncingStopped = _syncingTask.CancelAndWaitAsync();
        }
        await base.StopSerivceAsync().ConfigureAwait(false);
        remoteServerFactory.CurrentServerChanged -= OnServerChanged;
        UnsubscribeFromServer();
        await syncingStopped.ConfigureAwait(false);
    }

    private void UnsubscribeFromServer()
    {
        _historySyncServer?.HistoryChanged -= OnRemoteHistoryChanged;
        _historySyncServer = null;
        _currentServer?.PollStatusEvent -= OnPollStatusChanged;
        _currentServer = null;
    }

    private void OnServerChanged(object? sender, EventArgs e)
    {
        _syncingTask.Cancel();
        UnsubscribeFromServer();

        var currentServer = remoteServerFactory.Current;
        _currentServer = currentServer;
        SetRuntimeConfig();

        _historySyncServer = currentServer as IOfficialSyncServer;
        if (_historySyncServer is not null)
        {
            _historySyncServer.HistoryChanged += OnRemoteHistoryChanged;
            _currentServer.PollStatusEvent += OnPollStatusChanged;
        }

        _lastSyncTime = null;
        if (!remoteServerFactory.HasActiveServer)
        {
            trayIcon.SetStatusString(SERVICE_NAME, "Syncing Disabled.", false);
        }
        TriggerSyncTask();
    }

    private void SetRuntimeConfig()
    {
        var runtimeHistoryConfig = new RuntimeHistoryConfig
        {
            EnableSyncHistory = _currentServer is IOfficialSyncServer
                && _historyConfig.EnableSyncHistory
                && _historyConfig.EnableHistory,
        };

        runTimeConfig.SetConfig(runtimeHistoryConfig);
    }

    private void OnPollStatusChanged(object? sender, PollStatusEventArgs e)
    {
        // 当服务器重连成功时同步所有历史记录
        if (e.Status == PollStatus.Resumed)
        {
            TriggerSyncTask();
        }
        if (e.Status == PollStatus.StoppedDueToNetworkIssues && runTimeConfig.GetConfig<RuntimeHistoryConfig>().EnableSyncHistory)
        {
            trayIcon.SetStatusString(SERVICE_NAME, $"History synchronization failed with error: {e.Message}", error: true);
            _syncingTask.Cancel();
        }
    }

    private async void TriggerSyncTask()
    {
        Task syncingTask;
        lock (_syncStateLock)
        {
            if (_stopping)
            {
                return;
            }

            syncingTask = _syncingTask.Run();
        }

        try
        {
            await syncingTask;
        }
        catch (Exception ex) when (ex.GetBaseException() is EncryptionSyncException blocked)
        {
            trayIcon.SetStatusString(SERVICE_NAME, blocked.Message, error: true);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                return;
            }
            trayIcon.SetStatusString(SERVICE_NAME, $"History synchronization failed with error: {ex.Message}", error: true);
            Logger?.Write($"[{LOG_TAG}] 同步所有历史记录失败: {ex.Message}");
        }
    }

    private void OnHistoryConfigChanged(HistoryConfig cfg)
    {
        if (_historyConfig == cfg)
        {
            return;
        }

        _historyConfig = cfg;
        SetRuntimeConfig();
        TriggerSyncTask();
    }

    public Task SyncAllAsync()
    {
        _lastSyncTime = null;
        TriggerSyncTask();
        return Task.CompletedTask;
    }

    private async Task SyncTaskImpl(CancellationToken token)
    {
        if (runTimeConfig.GetConfig<RuntimeHistoryConfig>().EnableSyncHistory is false || _historySyncServer is null)
        {
            _lastSyncTime = null;
            trayIcon.SetStatusString(SERVICE_NAME, "Organizing local history records...", false);
            await historyManager.ConvertToLocalRecordsAsync(token).ConfigureAwait(false);
            trayIcon.SetStatusString(SERVICE_NAME, "Syncing Disabled.", false);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(syncSession.Token, token);
        token = linked.Token;
        IsSyncing = true;
        try
        {
            SyncingChanged?.Invoke();
            var serverTime = await _historySyncServer.GetServerTimeAsync(token).ConfigureAwait(false);
            var timeDifference = (DateTimeOffset.Now - serverTime).Duration().TotalMinutes;
            if (timeDifference > 5)
                throw new InvalidOperationException(I18n.Strings.ServerTimeError);

            using var pause = await historyManager.PauseCleanupAsync(token).ConfigureAwait(false);
            trayIcon.SetStatusString(SERVICE_NAME, "Synchronizing history...");
            historyTransferQueue.ResumeQueue();
            await historySyncer.SyncAllAsync(_lastSyncTime?.LocalDateTime, token).ConfigureAwait(false);
        }
        finally
        {
            IsSyncing = false;
            SyncingChanged?.Invoke();
        }

        while (!token.IsCancellationRequested)
        {
            await SaveServerTime(token).ConfigureAwait(false);
            trayIcon.SetStatusString(SERVICE_NAME, $"Synchronized. Last sync time {_lastSyncTime?.LocalDateTime.ToString("HH:mm")}", false);
            await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
        }
    }

    private async Task SaveServerTime(CancellationToken token)
    {
        if (_historySyncServer != null)
        {
            try
            {
                _lastSyncTime = await _historySyncServer.GetServerTimeAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { }
        }
    }

    private async void OnRemoteHistoryChanged(HistoryRecordDto historyRecordDto)
    {
        if (runTimeConfig.GetConfig<RuntimeHistoryConfig>().EnableSyncHistory is false)
        {
            return;
        }

        try
        {
            var token = syncSession.Token;
            await ApplyRemoteHistoryChangeAsync(historyRecordDto, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger?.Write($"[HistoryService] Failed to process remote history change: {ex.Message}");
        }
    }

    internal async Task ApplyRemoteHistoryChangeAsync(HistoryRecordDto dto, CancellationToken token)
    {
        // Use the paged merge and missing-metadata backfill rules for both tags and titles.
        var server = _historySyncServer;
        var supportsHistoryTags = server is not null && await server.SupportsHistoryTagsAsync(token);
        var supportsHistoryTitle = server is not null && await server.SupportsHistoryTitleAsync(token);
        await historyManager.SyncRemoteHistoryAsync([dto], supportsHistoryTags, supportsHistoryTitle, token);
        var record = await historyManager.GetSyncSnapshotAsync(new(dto.Type, dto.Hash), token);
        if (record is null || record.IsDeleted || record.IsLocalFileReady)
            return;
        var profile = record.ToProfile();
        await historyTransferQueue.EnqueueDownload(profile, forceResume: false, token);
    }

    protected override async Task HandleClipboard(ClipboardMetaInfomation clipboardMetaInfomation, Profile profile, CancellationToken token)
    {
        var filterConfig = configManager.GetConfig<ClipboardOwnerFilterConfig>();
        if (ClipboardOwnerFilterHelper.ShouldFilter(filterConfig, clipboardMetaInfomation.Owner))
        {
            return;
        }

        if (!CanRecordClipboard(clipboardMetaInfomation, profile))
            return;

        if (profile is TextProfile && clipboardMetaInfomation.Text is { } text
            && TextFilterHelper.ExcludesFromHistory(text, configManager.GetConfig<TextFilterConfig>()))
            return;

        if (ShouldRecordLocalProfile(profile, configManager.GetConfig<FileFilterConfig>()))
        {
            await historyManager.AddLocalProfile(profile, token: token);
        }
    }

    private bool CanRecordClipboard(ClipboardMetaInfomation clipboardMetaInfomation, Profile profile)
    {
        if (profile.Type == ProfileType.Unknown || profile is GroupProfile { ContainsRootDirectory: true })
            return false;

        if (profile is TextProfile textProfile && string.IsNullOrEmpty(textProfile.DisplayText))
            return false;

        if (clipboardMetaInfomation.Effects?.HasFlag(DragDropEffects.Move) == true)
            return false;

        return configManager.GetConfig<SyncConfig>().IgnoreExcludeForSyncSuggestion ||
            (clipboardMetaInfomation.ExcludeForSync != true && clipboardMetaInfomation.ExcludeForHistory != true);
    }

    internal static bool ShouldRecordLocalProfile(Profile profile, FileFilterConfig config)
    {
        var rules = config.FileFilterMode == "BlackList" ? config.BlackList : [];
        var historyFilter = new FileFilterConfig
        {
            FileFilterMode = "BlackList",
            BlackList = rules.Where(rule => rule.ExcludeFromHistory).ToList(),
        };
        return ContentControlHelper.IsFileAllowed(profile, historyFilter);
    }
}
