using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public sealed partial class HistoryRecordActions(HistoryManager historyManager, ProfileActionBuilder profileActionBuilder,
    LocalClipboardSetter localClipboardSetter, IProfileEnv profileEnv, IServiceProvider services, ILogger logger,
    HistoryOperationRunner operations, HistoryNotifications notifications, ConfigManager configManager)
{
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

    public async Task SetTitleAsync(HistoryRecordKey key, string title)
    {
        await historyManager.SetTitleAsync(key, title);
        if (await historyManager.GetSyncSnapshotAsync(key) is not { IsDeleted: false })
            throw new InvalidOperationException(I18n.Strings.HistoryExportRemoved);
    }

    public List<MenuItem> BuildDiagnosticActions(HistoryRecordVM record)
    {
        var actions = new List<MenuItem>();
        var isDiagnoseMode = configManager.GetConfig<ProgramConfig>().DiagnoseMode;
        if (isDiagnoseMode)
        {
            actions.Add(new MenuItem($"Hash: {record.Hash}", async () =>
            {
                try
                {
                    var profile = new TextProfile(record.Hash);
                    await operations.RunAsync(
                        "copy history hash",
                        token => localClipboardSetter.Set(profile, token));
                }
                catch (Exception ex)
                {
                    await logger.WriteAsync("Failed to copy history hash:", ex.Message);
                }
            }));
        }

        return actions;
    }

    // Copy, drag, the action menu and the recommended action must agree when an attachment disappears.
    internal async Task<Profile?> GetLocalProfileAsync(HistoryRecordVM row, CancellationToken token)
    {
        var record = row.ToHistoryRecord();
        var profile = record.ToProfile();
        if (await profile.IsDataComplete(true, token))
            return profile;

        row.IsLocalFileReady = false;
        record.IsLocalFileReady = false;
        await historyManager.UpdateHistoryLocalInfo(record, token);
        return null;
    }

    public async Task HandleRecommendedActionAsync(HistoryRecordVM record)
    {
        try
        {
            await operations.RunAsync("execute recommended history action", async token =>
            {
                if (!record.IsLocalFileReady || await GetLocalProfileAsync(record, token) is not { } profile)
                {
                    notifications.Show(I18n.Strings.RecommendedActionFileUnavailable);
                    return;
                }

                var action = await profileActionBuilder.GetPrimaryAction(profile, token);
                token.ThrowIfCancellationRequested();
                if (action?.Action is not { } execute)
                {
                    notifications.Show(I18n.Strings.NoRecommendedAction);
                    return;
                }

                execute();
            });
        }
        catch (Exception ex)
        {
            await logger.WriteAsync("Failed to execute recommended history action:", ex.Message);
            notifications.Show(string.Format(I18n.Strings.OperationFailedRetryMessage, ex.Message));
        }
    }

    public Task<List<MenuItem>> BuildActionsAsync(HistoryRecordVM record) =>
        operations.RunAsync(
            "build history record actions",
            token => BuildActionsCoreAsync(record, token),
            []);

    public Task MarkLocalFileMissingAsync(HistoryRecordVM record) =>
        operations.RunAsync("mark local history file missing", token =>
        {
            record.IsLocalFileReady = false;
            return historyManager.HandleLocalFileUnavailableAsync(record.Type, record.Hash, token);
        });

    private async Task<List<MenuItem>> BuildActionsCoreAsync(HistoryRecordVM record, CancellationToken token)
    {
        if (record.IsLocalFileReady && await GetLocalProfileAsync(record, token) is { } profile)
            return await profileActionBuilder.Build(profile, token);

        return MissingLocalFileActions(record.ToHistoryRecord());
    }

    private List<MenuItem> MissingLocalFileActions(HistoryRecord record)
    {
        var actions = new List<MenuItem>();
        if (record.FilePath.FirstOrDefault() is { } filePath &&
            Path.GetDirectoryName(filePath) is { Length: > 0 } containingFolder)
        {
            actions.Add(new MenuItem(
                I18n.Strings.CopyContainingFolderPath,
                () => _ = operations.RunAsync(
                    "copy missing history file containing folder",
                    token => localClipboardSetter.Set(new TextProfile(containingFolder), token))));
        }

        actions.Add(new MenuItem(
            I18n.Strings.ReloadLocalFile,
            () => _ = operations.RunAsync(
                "reload local history file",
                token => ReloadLocalHistoryFileAsync(record, token))));
        return actions;
    }

    private async Task ReloadLocalHistoryFileAsync(HistoryRecord record, CancellationToken token)
    {
        var profile = record.ToProfile();
        if (!await profile.IsLocalDataValid(false, token))
        {
            notifications.Show(I18n.Strings.UnableToCopyByMissingFile);
            return;
        }

        record.IsLocalFileReady = true;
        await historyManager.UpdateHistoryLocalInfo(record, token);
    }

    public Task<bool> FillDragPackage(object package, HistoryRecordVM record) =>
        operations.RunAsync(
            "fill history drag package",
            token => FillDragPackageCoreAsync(package, record, token),
            false);

    private async Task<bool> FillDragPackageCoreAsync(
        object package,
        HistoryRecordVM record,
        CancellationToken token)
    {
        if (await GetLocalProfileAsync(record, token) is not { } profile)
        {
            notifications.Show(I18n.Strings.UnableToCopyByMissingFile);
            return false;
        }

        var profileType = profile.GetType();
        var setterInterface = typeof(IClipboardSetter<>).MakeGenericType(profileType);

        if (services.GetService(setterInterface) is not IClipboardSetter setter)
        {
            await logger.WriteAsync($"No IClipboardSetter service is registered for type {profileType.Name}");
            return false;
        }

        try
        {
            var localInfo = await profile.Localize(profileEnv.GetPersistentDir(), token);
            await setter.FillPackage(package, localInfo.GetMetaInfomation());
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await logger.WriteAsync($"Failed to fill drag package: {ex.Message}");
            return false;
        }
    }
}
