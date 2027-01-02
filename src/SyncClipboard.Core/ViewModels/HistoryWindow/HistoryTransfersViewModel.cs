using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public sealed partial class HistoryTransfersViewModel(
    ConfigBase runtimeConfig, RemoteClipboardServerFactory remoteServerFactory,
    HistoryTransferQueue queue, HistoryManager historyManager, IThreadDispatcher dispatcher,
    HistoryOperationRunner operations, HistoryNotifications notifications,
    Lazy<IMainWindowDialog> messages) : ObservableObject, IDisposable
{
    private bool disposed;

    [ObservableProperty]
    private bool enableSyncHistory;
    private bool CanTransfer => EnableSyncHistory && remoteServerFactory.Current is IOfficialSyncServer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTransfers))]
    private int activeCount;
    public bool HasActiveTransfers => ActiveCount > 0;

    internal bool ShowEncryptionBlock()
    {
        if (!EnableSyncHistory || remoteServerFactory.EncryptionBlockReason is not { } reason)
            return false;
        notifications.Show(reason);
        return true;
    }

    internal void RefreshActiveCount() => ActiveCount = queue.ActiveTaskCount;

    internal event Action? SourceChanged;

    internal void Start()
    {
        EnableSyncHistory = runtimeConfig.GetConfig<RuntimeHistoryConfig>().EnableSyncHistory;
        runtimeConfig.ConfigChanged += OnHistoryConfigChanged;
        remoteServerFactory.CurrentServerChanged += OnCurrentServerChanged;
    }

    public void Dispose()
    {
        disposed = true;
        runtimeConfig.ConfigChanged -= OnHistoryConfigChanged;
        remoteServerFactory.CurrentServerChanged -= OnCurrentServerChanged;
    }

    private void OnCurrentServerChanged(object? sender, EventArgs e) =>
        _ = dispatcher.RunOnMainThreadAsync(() => SourceChanged?.Invoke());

    private void OnHistoryConfigChanged() =>
        _ = dispatcher.RunOnMainThreadAsync(() =>
        {
            if (disposed)
                return;
            var enabled = runtimeConfig.GetConfig<RuntimeHistoryConfig>().EnableSyncHistory;
            if (EnableSyncHistory == enabled)
                return;
            EnableSyncHistory = enabled;
            if (EnableSyncHistory)
                SourceChanged?.Invoke();
        });

    internal void AttachProgress(HistoryRecordVM row)
    {
        var task = queue.GetTaskByProfileId(Profile.GetProfileId(row.Type, row.Hash));
        if (task is not null)
            row.UpdateFromTask(task);
    }

    internal HistoryTransferFeed CreateFeed(Func<TransferTask, CancellationToken, Task> apply, ILogger logger) =>
        new(queue, dispatcher, apply, logger);

    [RelayCommand]
    private async Task DownloadRemoteProfile(HistoryRecordVM vm)
    {
        if (!CanTransfer || ShowEncryptionBlock())
            return;

        await operations.RunAsync("download remote history record", async operationToken =>
        {
            var record = vm.ToHistoryRecord();
            var profile = record.ToProfile();

            if (await profile.IsLocalDataValid(false, operationToken))
            {
                record.IsLocalFileReady = true;
                await historyManager.UpdateHistoryLocalInfo(record, operationToken);
                return;
            }

            _ = await queue.EnqueueDownload(profile, forceResume: true, ct: operationToken);
        });
    }

    [RelayCommand]
    private async Task UploadLocalHistoryAsync(HistoryRecordVM vm)
    {
        if (!CanTransfer || ShowEncryptionBlock())
            return;

        var record = vm.ToHistoryRecord();
        var profile = record.ToProfile();
        var valid = await profile.IsDataComplete(false, CancellationToken.None);
        if (!valid)
        {
            notifications.Show("Local file is missing or changed, this record will be removed.");
            record.IsLocalFileReady = false;
            await historyManager.UpdateHistoryLocalInfo(record);
            return;
        }

        string? validationError;
        try
        {
            validationError = await ContentControlHelper.IsContentValid(profile, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notifications.Show(string.Format(I18n.Strings.OperationFailedRetryMessage, ex.Message));
            return;
        }

        if (validationError != null)
        {
            var confirmed = await messages.Value.ShowConfirmationAsync(
                I18n.Strings.UploadWarning,
                $"{validationError}\n\n{I18n.Strings.ContinueUpload}");
            if (!confirmed)
                return;
        }

        _ = await queue.EnqueueUpload(profile, forceResume: true, ct: CancellationToken.None);
    }

    [RelayCommand]
    private void CancelUpload(HistoryRecordVM vm)
    {
        var profileId = Profile.GetProfileId(vm.Type, vm.Hash);
        queue.CancelUpload(profileId);
    }

    [RelayCommand]
    private void CancelDownload(HistoryRecordVM vm)
    {
        var profileId = Profile.GetProfileId(vm.Type, vm.Hash);
        queue.CancelDownload(profileId);
    }
}
