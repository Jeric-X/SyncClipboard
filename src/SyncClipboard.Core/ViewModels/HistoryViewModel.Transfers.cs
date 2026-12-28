using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public partial class HistoryViewModel
{
    private HistoryTransferFeed? transferFeed;

    internal void StopTransferUpdates()
    {
        transferFeed?.Dispose();
        transferFeed = null;
    }

    private async Task StartTransferUpdatesAsync(bool transfersOnly, CancellationToken token)
    {
        transferFeed = new HistoryTransferFeed(_transferQueue, _threadDispatcher, ApplyTransferAsync, logger);
        IsLoadingLocal = transfersOnly;
        try
        {
            await transferFeed.StartAsync(transfersOnly, token);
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

    internal Task ApplyTransferAsync(TransferTask task, CancellationToken token)
    {
        var vm = allHistoryItems.FirstOrDefault(r => Profile.GetProfileId(r.Type, r.Hash) == task.ProfileId);
        if (SelectedFilter == HistoryFilterType.Transferring)
            return UpdateTransferringRecordAsync(vm, task, token);

        vm?.UpdateFromTask(task);
        return Task.CompletedTask;
    }

    private void InitVMTransferStatus(HistoryRecordVM vm)
    {
        var profileId = Profile.GetProfileId(vm.Type, vm.Hash);
        var task = _transferQueue.GetTaskByProfileId(profileId);

        if (task != null)
        {
            vm.UpdateFromTask(task);
        }
    }

    [RelayCommand]
    private async Task DownloadRemoteProfile(HistoryRecordVM vm)
    {
        if (historySyncServer is null)
            return;

        await Operations.RunAsync("download remote history record", async operationToken =>
        {
            var record = vm.ToHistoryRecord();
            var profile = record.ToProfile();

            if (await profile.IsLocalDataValid(false, operationToken))
            {
                record.IsLocalFileReady = true;
                await historyManager.UpdateHistoryLocalInfo(record, operationToken);
                return;
            }

            _ = await _transferQueue.EnqueueDownload(profile, forceResume: true, ct: operationToken);
        });
    }

    [RelayCommand]
    private async Task UploadLocalHistoryAsync(HistoryRecordVM vm)
    {
        if (historySyncServer == null)
            return;

        var record = vm.ToHistoryRecord();
        var profile = record.ToProfile();
        var valid = await profile.IsDataComplete(false, CancellationToken.None);
        if (!valid)
        {
            ShowWindowToastInfo("Local file is missing or changed, this record will be removed.");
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
            ShowWindowToastInfo(string.Format(I18n.Strings.OperationFailedRetryMessage, ex.Message));
            return;
        }

        if (validationError != null)
        {
            var dialog = AppCore.Current.Services.GetRequiredKeyedService<IMainWindowDialog>("HistoryWindow");
            var confirmed = await dialog.ShowConfirmationAsync(
                I18n.Strings.UploadWarning,
                $"{validationError}\n\n{I18n.Strings.ContinueUpload}");
            if (!confirmed)
                return;
        }

        _ = await _transferQueue.EnqueueUpload(profile, forceResume: true, ct: CancellationToken.None);
    }

    [RelayCommand]
    private void CancelUpload(HistoryRecordVM vm)
    {
        var profileId = Profile.GetProfileId(vm.Type, vm.Hash);
        _transferQueue.CancelUpload(profileId);
    }

    [RelayCommand]
    private void CancelDownload(HistoryRecordVM vm)
    {
        var profileId = Profile.GetProfileId(vm.Type, vm.Hash);
        _transferQueue.CancelDownload(profileId);
    }

    private async Task UpdateTransferringRecordAsync(HistoryRecordVM? vm, TransferTask task, CancellationToken token)
    {
        if (vm is null)
        {
            var record = await HistoryManager.ToRemoteHistoryRecord(task.Profile, token);
            token.ThrowIfCancellationRequested();
            vm = new HistoryRecordVM(record) { SortByLastAccessed = SortByLastAccessed };
            vm.UpdateFromTask(task);
            if (!IsMatchUiFilter(vm))
                return;

            allHistoryItems.Add(vm);
            _ = Task.Run(async () =>
            {
                var stored = await historyManager.GetHistoryRecord(await task.Profile.GetHash(token), task.Profile.Type, token);
                if (stored is not null && !token.IsCancellationRequested)
                    RecordEntityUpdated(stored);
            }, token);
        }
        else
        {
            var updated = vm.DeepCopy();
            updated.UpdateFromTask(task);
            if (IsMatchUiFilter(updated))
                vm.UpdateFromTask(task);
            else
                RemoveInsert(vm, null);
        }
        await Task.Delay(OperatingSystem.IsWindows() ? 10 : 20, token);
    }
}
