using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using NativeNotification.Interface;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Utilities.Keyboard;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Core.UserServices;

public class DownloadService : Service
{
    private readonly static string SERVICE_NAME = I18n.Strings.DownloadService;
    private const string LOG_TAG = "PULL";
    private bool _isEventDrivenModeActive = false;
    private bool _isQuickDownload = false;
    private readonly Lock _serviceStateLocker = new();
    private ProgressToastReporter? _toastReporter;
    private Profile? _remoteProfileCache;
    private Profile? _localProfileCache;
    private readonly SingletonTask _singleDownloadTask = new();
    private int _nonServerErrorTimes = 0;

    private bool _downServiceChangingLocal = false;

    private readonly INotificationManager _notificationManager;
    private readonly ILogger _logger;
    private readonly ConfigManager _configManager;
    private readonly IClipboardFactory _clipboardFactory;
    private readonly IServiceProvider _serviceProvider;
    private readonly LocalClipboardSetter _localClipboardSetter;
    private readonly IClipboardChangingListener _clipboardListener;
    private readonly IClipboardMoniter _clipboardMoniter;
    private readonly ITrayIcon _trayIcon;
    private readonly IMessenger _messenger;
    private readonly VirtualKeyboard _keyboard;
    private readonly HotkeyManager _hotkeyManager;
    private readonly UploadService _uploadService;
    private readonly RemoteClipboardServerFactory _remoteClipboardServerFactory;
    private readonly HistoryManager _historyManager;
    private readonly ProfileNotificationHelper _clipboardNotificationHelper;
    private IRemoteClipboardServer? _subscribedRemoteServer;
    private SyncConfig _syncConfig;
    private ServerConfig _serverConfig;

    private bool SwitchOn => _syncConfig.SyncSwitchOn && _syncConfig.PullSwitchOn && _remoteClipboardServerFactory.HasActiveServer;
    private bool ClientSwitchOn => _syncConfig.SyncSwitchOn && _remoteClipboardServerFactory.HasActiveServer;

    #region Hotkey
    private UniqueCommandCollection CommandCollection => new(PageDefinition.SyncSetting.Title, PageDefinition.SyncSetting.FontIcon!)
    {
        Commands = {
            new UniqueCommand(
                I18n.Strings.SwitchClipboardSyncing,
                CommandIds.SwitchClipboardSyncing,
                () => SwitchClipboardSyncing(!_syncConfig.SyncSwitchOn)
            ),
            new UniqueCommand(
                I18n.Strings.SwitchBuiltInServer,
                CommandIds.SwitchBuiltInServer,
                () => SwitchBuiltInServer(!_serverConfig.SwitchOn)
            ),
            _uploadService.QuickUploadCommand,
            _uploadService.QuickUploadWithoutFilterCommand,
            new UniqueCommand(
                I18n.Strings.DownloadOnce,
                CommandIds.DownloadOnce,
                QuickDownload
            ),
            _uploadService.CopyAndQuickUploadCommand,
            _uploadService.CopyAndQuickUploadWithoutFilterCommand,
            new UniqueCommand(
                I18n.Strings.DownloadAndPaste,
                CommandIds.DownloadAndPaste,
                QuickDownloadAndPaste
            ),
        }
    };

    private void SwitchClipboardSyncing(bool isOn)
    {
        _configManager.SetConfig(_syncConfig with { SyncSwitchOn = isOn });
        var notification = _notificationManager.Shared;
        notification.Title = isOn ? I18n.Strings.SwitchOnClipboardSyncing : I18n.Strings.SwitchOffClipboardSyncing;
        notification.Show(new NotificationDeliverOption { Duration = TimeSpan.FromSeconds(2) });
    }

    private void SwitchBuiltInServer(bool isOn)
    {
        _configManager.SetConfig(_serverConfig with { SwitchOn = isOn });
        var notification = _notificationManager.Shared;
        notification.Title = isOn ? I18n.Strings.SwitchOnBuiltInServer : I18n.Strings.SwitchOffBuiltInServer;
        notification.Show(new NotificationDeliverOption { Duration = TimeSpan.FromSeconds(2) });
    }

    #endregion

    public DownloadService(
    IServiceProvider serviceProvider,
        IMessenger messenger,
        UploadService uploadService,
        VirtualKeyboard keyboard,
        IClipboardMoniter clipboardMoniter,
        IClipboardChangingListener clipboardChangingListener,
        HotkeyManager hotkeyManager,
        RemoteClipboardServerFactory remoteClipboardServerFactory,
        ProfileNotificationHelper clipboardNotificationHelper,
        LocalClipboardSetter localClipboardSetter)
    {
        _serviceProvider = serviceProvider;
        _logger = _serviceProvider.GetRequiredService<ILogger>();
        _configManager = _serviceProvider.GetRequiredService<ConfigManager>();
        _configManager.ListenConfig<SyncConfig>(SyncConfigChanged);
        _syncConfig = _configManager.GetConfig<SyncConfig>();
        _configManager.ListenConfig<ServerConfig>(ServerConfigChanged);
        _serverConfig = _configManager.GetConfig<ServerConfig>();
        _clipboardFactory = _serviceProvider.GetRequiredService<IClipboardFactory>();
        _notificationManager = _serviceProvider.GetRequiredService<INotificationManager>();
        _trayIcon = _serviceProvider.GetRequiredService<ITrayIcon>();
        _messenger = messenger;
        _uploadService = uploadService;
        _keyboard = keyboard;
        _hotkeyManager = hotkeyManager;
        _clipboardMoniter = clipboardMoniter;
        _clipboardListener = clipboardChangingListener;
        _remoteClipboardServerFactory = remoteClipboardServerFactory;
        _historyManager = _serviceProvider.GetRequiredService<HistoryManager>();
        _clipboardNotificationHelper = clipboardNotificationHelper;
        _localClipboardSetter = localClipboardSetter;

        _hotkeyManager.RegisterCommands(CommandCollection);
    }

    private void SyncConfigChanged(SyncConfig newConfig)
    {
        _syncConfig = newConfig;
        StopAndReload();
    }

    private void ServerConfigChanged(ServerConfig newConfig)
    {
        _serverConfig = newConfig;
        StopAndReload();
    }

    private void StopAndReload()
    {
        SwitchOffEventMode();
        ReLoad();
    }

    private void StopAndReloadByNewClipboard()
    {
        if (_downServiceChangingLocal)
            return;
        StopAndReload();
    }

    private void OnCurrentServerChanged(object? sender, EventArgs e)
    {
        _logger.Write(LOG_TAG, "Current server changed, restarting download service");
        StopAndReload();
    }

    private void ReLoad()
    {
        if (ClientSwitchOn)
            _trayIcon.SetActiveStatus(true);
        else
            _trayIcon.SetActiveStatus(false);

        if (SwitchOn)
            SwitchOnEventMode();
        else
            SwitchOffEventMode();
    }

    protected override void StartService()
    {
        _remoteClipboardServerFactory.CurrentServerChanged += OnCurrentServerChanged;
        ReLoad();
    }

    protected override void StopSerivce()
    {
        SwitchOffEventMode();
        _remoteClipboardServerFactory.CurrentServerChanged -= OnCurrentServerChanged;
    }

    private void SwitchOnEventMode()
    {
        lock (_serviceStateLocker)
        {
            if (!_isEventDrivenModeActive)
            {
                SetStartStatus();

                _isEventDrivenModeActive = true;
                _clipboardMoniter.ClipboardChanged -= StopAndReloadByNewClipboard;
                _clipboardMoniter.ClipboardChanged += StopAndReloadByNewClipboard;
                _clipboardListener.Changed -= ClipboardProfileChanged;
                _clipboardListener.Changed += ClipboardProfileChanged;

                // 订阅远程剪贴板服务器的RemoteProfileChanged事件
                var remoteServer = _remoteClipboardServerFactory.Current;
                _subscribedRemoteServer = remoteServer;
                remoteServer.PollStatusEvent -= OnPollStatusChanged;
                remoteServer.PollStatusEvent += OnPollStatusChanged;

                remoteServer.RemoteProfileChanged -= OnRemoteProfileChanged;
                remoteServer.RemoteProfileChanged += OnRemoteProfileChanged;
            }
        }
    }

    private void SwitchOffEventMode()
    {
        lock (_serviceStateLocker)
        {
            if (_isEventDrivenModeActive)
            {
                _isEventDrivenModeActive = false;
                _singleDownloadTask.Cancel();

                _clipboardMoniter.ClipboardChanged -= StopAndReloadByNewClipboard;
                _clipboardListener.Changed -= ClipboardProfileChanged;

                var remoteServer = _subscribedRemoteServer;
                _subscribedRemoteServer = null;
                if (remoteServer is not null)
                {
                    remoteServer.RemoteProfileChanged -= OnRemoteProfileChanged;
                    remoteServer.PollStatusEvent -= OnPollStatusChanged;
                }

                _localProfileCache = null;
                SetStopStatus();
            }
        }
    }

    public void SetRemoteCache(Profile profile)
    {
        if (profile.Type != ProfileType.Unknown)
        {
            _remoteProfileCache = profile;
        }
    }

    private void SetStartStatus()
    {
        _trayIcon.SetStatusString(SERVICE_NAME, "Running.", false);
        _logger.Write(LOG_TAG, "Event-driven mode started");
    }

    private void SetStopStatus()
    {
        _trayIcon.SetStatusString(SERVICE_NAME, "Stopped.", false);
        _logger.Write(LOG_TAG, "Event-driven mode stopped");
    }

    private async void OnRemoteProfileChanged(object? sender, ProfileChangedEventArgs e)
    {
        var remoteProfile = e.NewProfile;
        await _logger.WriteAsync(LOG_TAG, $"Remote profile changed: {remoteProfile.Type}");

        try
        {
            await _singleDownloadTask.Run(token => HandleRemoteProfileChange(remoteProfile, token));
        }
        catch (Exception ex)
        {
            await _logger.WriteAsync(LOG_TAG, $"Error handling remote profile change: {ex.Message}");
        }
    }

    private async Task<bool> HandleRemoteProfileChange(Profile remoteProfile, CancellationToken token)
    {
        if (!await NeedUpdate(remoteProfile, token))
        {
            return false;
        }

        await SyncService.remoteProfilemutex.WaitAsync(token);
        using var remoteProfileMutexGuard = new ScopeGuard(() => SyncService.remoteProfilemutex.Release());

        await LocalClipboard.Semaphore.WaitAsync(token);
        using var localClipboardGuard = new ScopeGuard(() => LocalClipboard.Semaphore.Release());

        return await DownloadRemoteProfile(remoteProfile, token);
    }

    private void ClipboardProfileChanged(ClipboardMetaInfomation _, Profile profile)
    {
        _localProfileCache = profile;
    }

    private void OnPollStatusChanged(object? sender, PollStatusEventArgs e)
    {
        switch (e.Status)
        {
            case PollStatus.EncryptionRequired:
                _trayIcon.SetStatusString(SERVICE_NAME, e.Message ?? I18n.Strings.EncryptionError, true);
                break;

            case PollStatus.StoppedDueToNetworkIssues:
                _trayIcon.SetStatusString(SERVICE_NAME, "Unable to query remote clipboard.", true);
                break;

            case PollStatus.Resumed:
                _trayIcon.SetStatusString(SERVICE_NAME, "Running.", false);
                break;

            default:
                _logger.Write(LOG_TAG, $"Unknown poll status: {e.Status}");
                break;
        }
    }

    public override void RegistEventHandler()
    {
        Event.RegistEventHandler(SyncService.PUSH_START_ENENT_NAME, PushStartedHandler);
        Event.RegistEventHandler(SyncService.PUSH_STOP_ENENT_NAME, PushStoppedHandler);
    }

    public override void UnRegistEventHandler()
    {
        Event.UnRegistEventHandler(SyncService.PUSH_START_ENENT_NAME, PushStartedHandler);
        Event.UnRegistEventHandler(SyncService.PUSH_STOP_ENENT_NAME, PushStoppedHandler);
    }

    public void PushStartedHandler()
    {
        _logger.Write(LOG_TAG, "due to upload service start, cancel");
        SwitchOffEventMode();
    }

    public void PushStoppedHandler()
    {
        _logger.Write(LOG_TAG, "due to upload service stop, restart");
        StopAndReload();
    }

    private async Task<bool> NeedUpdate(Profile remoteProfile, CancellationToken token)
    {
        if (!_isQuickDownload && await Profile.Same(remoteProfile, _remoteProfileCache, token))
        {
            return false;
        }
        return true;
    }

    private async Task<Profile?> GetHistoryProfile(Profile remoteProfile, CancellationToken token)
    {
        var hash = await remoteProfile.GetHash(token);
        if (string.IsNullOrEmpty(hash))
            return null;

        var historyRecord = await _historyManager.GetHistoryRecord(hash, remoteProfile.Type, token);
        if (historyRecord is null || historyRecord.IsDeleted || !historyRecord.IsLocalFileReady)
            return null;

        try
        {
            var cachedProfile = historyRecord.ToProfile();
            var profileEnv = _serviceProvider.GetRequiredService<IProfileEnv>();
            var valid = await cachedProfile.TryLocalize(profileEnv.GetPersistentDir(), false, token);
            if (!valid)
            {
                historyRecord.IsLocalFileReady = false;
                await _historyManager.UpdateHistoryLocalInfo(historyRecord, token);
                return null;
            }

            if (await Profile.Same(cachedProfile, remoteProfile, token))
            {
                return cachedProfile;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _logger.WriteAsync(LOG_TAG, $"Failed to localize history cache: {ex.Message}");
            throw;
        }
        return null;
    }

    private async Task<bool> DownloadRemoteProfile(Profile profile, CancellationToken token)
    {
        _trayIcon.SetStatusString(SERVICE_NAME, "Downloading");
        _trayIcon.ShowDownloadAnimation();
        try
        {
            var applied = true;
            var currentLocalProfile = await _clipboardFactory.CreateProfileFromLocal(token, waitForFormats: false);
            if (await Profile.Same(currentLocalProfile, profile, token))
            {
                await _logger.WriteAsync(LOG_TAG, "Local clipboard is already same as remote profile, skipping download");
            }
            else
            {
                applied = await DownloadAndSetRemoteProfileToLocal(profile, token);
                _remoteProfileCache = profile;
                _nonServerErrorTimes = 0;
            }
            _trayIcon.SetStatusString(SERVICE_NAME, "Running.", false);
            return applied;
        }
        catch when (token.IsCancellationRequested)
        {
            await _logger.WriteAsync(LOG_TAG, "Canceled");
            throw;
        }
        catch (Exception ex) when (ex.GetBaseException() is EncryptionSyncException blocked)
        {
            ReportEncryptionBlock(blocked, _isQuickDownload);
        }
        catch (RemoteServerException ex)
        {
            await _logger.WriteAsync(LOG_TAG, $"Error downloading remote profile: {ex.Message}");
            _trayIcon.SetStatusString(SERVICE_NAME, $"Remote server Exception\n{ex.Message}", true);
            _notificationManager.ShowText(I18n.Strings.FailedToDownloadClipboard, ex.Message);
        }
        catch (Exception ex)
        {
            _nonServerErrorTimes++;
            _trayIcon.SetStatusString(SERVICE_NAME, $"Error. Failed times: {_nonServerErrorTimes}.\n{ex.Message}", true);
            await _logger.WriteAsync(LOG_TAG, ex.Message);

            if (_nonServerErrorTimes > _syncConfig.RetryTimes)
            {
                _notificationManager.ShowText(I18n.Strings.FailedToDownloadClipboard, ex.Message);
                SwitchOffEventMode();
                _trayIcon.SetStatusString(SERVICE_NAME, $"Error for.\n{ex.Message}", true);
            }
        }
        finally
        {
            _trayIcon.StopAnimation();
            _downServiceChangingLocal = false;
            _messenger.Send(profile, SyncService.PULL_STOP_ENENT_NAME);
        }
        return false;
    }

    private async Task<bool> DownloadAndSetRemoteProfileToLocal(Profile remoteProfile, CancellationToken cancelToken)
    {
        if (await Profile.Same(remoteProfile, _remoteProfileCache, cancelToken))
        {
            remoteProfile = _remoteProfileCache!;
        }
        else
        {
            var cachedProfile = await GetHistoryProfile(remoteProfile, cancelToken);
            if (cachedProfile is not null)
            {
                remoteProfile = cachedProfile;
                await _logger.WriteAsync(SERVICE_NAME, $"Loaded from cache: {cachedProfile.Type}");
            }
            else
            {
                var enableHistory = _configManager.GetConfig<HistoryConfig>().EnableHistory;
                if (remoteProfile.HasTransferData)
                {
                    if (enableHistory)
                        await _historyManager.AddRemoteProfile(remoteProfile, cancelToken);

                    await DownloadFileProfileData(remoteProfile, cancelToken);
                }
                else if (!await remoteProfile.IsLocalDataValid(false, cancelToken))
                {
                    throw new ProfileDataDownloadException("Remote inline data does not match the profile hash.");
                }

                if (enableHistory)
                    await _historyManager.AddLocalProfile(remoteProfile, token: cancelToken);
            }
        }
        _downServiceChangingLocal = true;
        _messenger.Send(EmptyMessage.Instance, SyncService.PULL_START_ENENT_NAME);

        if (!await IsLocalProfileObsolete(cancelToken))
        {
            await _localClipboardSetter.Set(remoteProfile, cancelToken, false);
            _localProfileCache = remoteProfile;
            await _logger.WriteAsync(SERVICE_NAME, $"Applied remote profile: {remoteProfile.Type}");

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancelToken);   // 设置本地剪贴板可能有延迟，延迟发送事件
            if (_syncConfig.NotifyOnDownloaded)
            {
                _clipboardNotificationHelper.Notify(remoteProfile, cancelToken);
            }
            return true;
        }
        else
        {
            await _logger.WriteAsync(LOG_TAG, "Skipped setting remote profile because the local clipboard changed");
        }
        return false;
    }

    private async Task DownloadFileProfileData(Profile profile, CancellationToken cancelToken)
    {
        await _logger.WriteAsync($"Downloading: {profile.Type}");

        for (int i = 0; i <= _syncConfig.RetryTimes; i++)
        {
            _toastReporter?.CancelSicent();
            _toastReporter = new ProgressToastReporter(
                SERVICE_NAME,
                profile.ShortDisplayText,
                I18n.Strings.DownloadingFile,
                useToast: _syncConfig.NotifyFileSyncProgress);

            try
            {
                var remoteServer = _remoteClipboardServerFactory.Current;
                await remoteServer.DownloadProfileDataAsync(profile, _toastReporter, cancelToken);
                return;
            }
            catch (ProfileDataDownloadException ex) when (i < _syncConfig.RetryTimes)
            {
                _toastReporter?.CancelSicent();
                _toastReporter = null;
                _trayIcon.SetStatusString(SERVICE_NAME, string.Format(I18n.Strings.UploadFailedStatus, i + 1, ex.Message), true);
                await _logger.WriteAsync(LOG_TAG, $"Download attempt {i + 1} failed: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(_syncConfig.IntervalTime), cancelToken);
            }
            finally
            {
                _toastReporter?.CancelSicent();
                _toastReporter = null;
            }
        }
    }

    private async Task<bool> IsLocalProfileObsolete(CancellationToken token)
    {
        if (_localProfileCache is null)
        {
            return false;
        }
        var profile = await _clipboardFactory.CreateProfileFromLocal(token, waitForFormats: false);
        return !await Profile.Same(profile, _localProfileCache, token);
    }

    private void QuickDownload() => QuickDownload(false);

    private void QuickDownloadAndPaste() => QuickDownload(true);

    private void ReportEncryptionBlock(EncryptionSyncException blocked, bool notify)
    {
        _trayIcon.SetStatusString(SERVICE_NAME, blocked.Message, true);
        if (notify)
            _notificationManager.ShowText(I18n.Strings.EncryptionPaused, blocked.Message);
    }

    private async void QuickDownload(bool paste)
    {
        if (!_remoteClipboardServerFactory.HasActiveServer)
        {
            _notificationManager.ShowText("SyncClipboard", I18n.Strings.SyncAccountNotSelected);
            return;
        }

        try
        {
            if (paste && _hotkeyManager.HotkeyStatusMap.TryGetValue(CommandIds.DownloadAndPaste, out var status) &&
                status.Hotkey is not null)
            {
                _keyboard.ReleaseKeys(status.Hotkey);
            }

            var remoteServer = _remoteClipboardServerFactory.Current;
            if (remoteServer != null)
            {
                await _singleDownloadTask.Run(async token =>
                {
                    _remoteProfileCache = null;
                    _isQuickDownload = true;
                    try
                    {
                        _localProfileCache = await _clipboardFactory.CreateProfileFromLocal(token, waitForFormats: false);
                        var remoteProfile = await remoteServer.GetProfileAsync(token);
                        var applied = await HandleRemoteProfileChange(remoteProfile, token);
                        token.ThrowIfCancellationRequested();
                        if (paste && applied)
                        {
                            _keyboard.Paste();
                        }
                    }
                    finally
                    {
                        _isQuickDownload = false;
                    }
                });
            }
        }
        catch (Exception ex) when (ex.GetBaseException() is EncryptionSyncException blocked)
        {
            ReportEncryptionBlock(blocked, notify: true);
        }
        catch (Exception ex)
        {
            await _logger.WriteAsync(LOG_TAG, $"Quick download failed: {ex.Message}");
            _notificationManager.ShowText(I18n.Strings.FailedToDownloadClipboard, ex.Message);
        }
    }
}
