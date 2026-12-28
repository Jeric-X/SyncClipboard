using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

internal sealed class HistoryRecordActions(HistoryManager historyManager, ProfileActionBuilder profileActionBuilder,
    LocalClipboardSetter localClipboardSetter, IProfileEnv profileEnv, IServiceProvider services, ILogger logger,
    HistoryOperationRunner operations, Action<string> notify)
{
    public async Task HandleRecommendedActionAsync(HistoryRecordVM record)
    {
        try
        {
            await operations.RunAsync("execute recommended history action", async token =>
            {
                if (!record.IsLocalFileReady)
                {
                    notify(I18n.Strings.RecommendedActionFileUnavailable);
                    return;
                }

                var historyRecord = record.ToHistoryRecord();
                var profile = historyRecord.ToProfile();
                if (!await profile.IsDataComplete(true, token))
                {
                    record.IsLocalFileReady = false;
                    historyRecord.IsLocalFileReady = false;
                    await historyManager.UpdateHistoryLocalInfo(historyRecord, token);
                    notify(I18n.Strings.RecommendedActionFileUnavailable);
                    return;
                }

                var action = await profileActionBuilder.GetPrimaryAction(profile, token);
                token.ThrowIfCancellationRequested();
                if (action?.Action is not { } execute)
                {
                    notify(I18n.Strings.NoRecommendedAction);
                    return;
                }

                execute();
            });
        }
        catch (Exception ex)
        {
            await logger.WriteAsync("Failed to execute recommended history action:", ex.Message);
            notify(string.Format(I18n.Strings.OperationFailedRetryMessage, ex.Message));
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
        var actions = new List<MenuItem>();
        var historyRecord = record.ToHistoryRecord();
        if (!historyRecord.IsLocalFileReady)
        {
            AddMissingLocalFileActions(actions, historyRecord);
            return actions;
        }

        var profile = historyRecord.ToProfile();
        var valid = await profile.IsDataComplete(true, token);

        if (!valid)
        {
            historyRecord.IsLocalFileReady = false;
            await historyManager.UpdateHistoryLocalInfo(historyRecord, token);
            AddMissingLocalFileActions(actions, historyRecord);
        }
        else
        {
            var menuItems = await profileActionBuilder.Build(profile, token);
            actions.AddRange(menuItems);
        }
        return actions;
    }

    private void AddMissingLocalFileActions(List<MenuItem> actions, HistoryRecord record)
    {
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
    }

    private async Task ReloadLocalHistoryFileAsync(HistoryRecord record, CancellationToken token)
    {
        var profile = record.ToProfile();
        if (!await profile.IsLocalDataValid(false, token))
        {
            notify(I18n.Strings.UnableToCopyByMissingFile);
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
        var historyRecord = record.ToHistoryRecord();
        var profile = historyRecord.ToProfile();
        var valid = await profile.IsDataComplete(true, token);
        if (!valid)
        {
            historyRecord.IsLocalFileReady = false;
            await historyManager.UpdateHistoryLocalInfo(historyRecord, token);
            notify(I18n.Strings.UnableToCopyByMissingFile);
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
