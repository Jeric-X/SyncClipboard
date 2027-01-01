using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Desktop.Interfaces;
using SyncClipboard.Desktop.Views;
using SyncClipboard.Desktop.Services;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.Utilities;

public sealed class HistoryExportDialogPresenter(IServiceProvider services, HistoryManager manager) : IHistoryExportDialog
{
    public async Task ShowAsync(IReadOnlyList<HistoryRecordKey>? selected = null, bool fromHistoryWindow = false)
    {
        object windowService = fromHistoryWindow
            ? services.GetRequiredService<IHistoryWindow>()
            : services.GetRequiredService<IMainWindow>();
        var owner = windowService is IWindowProvider provider
            ? provider.GetOrCreateWindow()
            : (Window)windowService;
        var messages = new AvaloniaDialog(owner);
        using var session = manager.TryBeginBackupSession();
        if (session is null)
        {
            await messages.ShowMessageAsync(Strings.HistoryExport, Strings.HistoryExportBusy);
            return;
        }
        var history = fromHistoryWindow ? services.GetRequiredService<HistoryViewModel>() : null;
        using var hold = history?.HoldForModalOperation();
        var topmost = owner.Topmost;
        try
        {
            owner.Topmost = false;
            async Task<string?> PickDirectory()
            {
                using var pickerHold = history?.HoldForNativeFolderPicker();
                var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = Strings.HistoryExportChooseDirectory,
                    AllowMultiple = false
                });
                return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            }
            var directory = await PickDirectory();
            if (directory is null)
                return;
            using var scope = services.CreateScope();
            var viewModel = scope.ServiceProvider.GetRequiredService<HistoryExportViewModel>();
            var dialog = new HistoryExportDialog(viewModel,
                () => viewModel.InitializeAsync(directory, selected, PickDirectory));
            await dialog.ShowAsync(owner);
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(Strings.HistoryExport, string.Format(Strings.HistoryExportFailed, ex.Message));
        }
        finally
        {
            owner.Topmost = topmost;
        }
    }
}
