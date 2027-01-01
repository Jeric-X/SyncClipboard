using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.WinUI3.Interfaces;
using SyncClipboard.WinUI3.Services;
using SyncClipboard.WinUI3.Views;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SyncClipboard.WinUI3.Utilities;

public sealed class HistoryExportDialogPresenter(IServiceProvider services, HistoryManager manager) : IHistoryExportDialog
{
    public async Task ShowAsync(IReadOnlyList<HistoryRecordKey>? selected = null, bool fromHistoryWindow = false)
    {
        object service = fromHistoryWindow
            ? services.GetRequiredService<IHistoryWindow>()
            : services.GetRequiredService<IMainWindow>();
        var owner = service is IWindowProvider provider ? provider.GetOrCreateWindow() : (Window)service;
        var messages = new WinUIDialog(owner);
        using var session = manager.TryBeginBackupSession();
        if (session is null)
        {
            await messages.ShowMessageAsync(Strings.HistoryExport, Strings.HistoryExportBusy);
            return;
        }
        var history = fromHistoryWindow ? services.GetRequiredService<HistoryViewModel>() : null;
        using var hold = history?.HoldForModalOperation();
        try
        {
            if (history is not null)
                ((IWindow)owner).SetTopmost(false);
            async Task<string?> PickDirectory()
            {
                using var pickerHold = history?.HoldForNativeFolderPicker();
                var picker = new FolderPicker(owner.AppWindow.Id)
                {
                    SuggestedStartLocation = PickerLocationId.ComputerFolder,
                    CommitButtonText = Strings.HistoryExportChooseDirectory
                };
                return (await picker.PickSingleFolderAsync())?.Path;
            }
            var directory = await PickDirectory();
            if (directory is null || owner.Content?.XamlRoot is not { } xamlRoot)
                return;
            using var scope = services.CreateScope();
            var viewModel = scope.ServiceProvider.GetRequiredService<HistoryExportViewModel>();
            var dialog = new HistoryExportDialog(viewModel,
                () => viewModel.InitializeAsync(directory, selected, PickDirectory))
            { XamlRoot = xamlRoot };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(Strings.HistoryExport, string.Format(Strings.HistoryExportFailed, ex.Message));
        }
        finally
        {
            if (history is not null)
                ((IWindow)owner).SetTopmost(history.IsTopmost);
        }
    }
}
