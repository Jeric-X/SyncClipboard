using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.WinUI3.Interfaces;
using SyncClipboard.WinUI3.Services;
using SyncClipboard.WinUI3.Views;
using System;
using System.Threading.Tasks;

namespace SyncClipboard.WinUI3.Utilities;

public sealed class HistoryImportDialogPresenter(IServiceProvider services, HistoryManager manager) : IHistoryImportDialog
{
    public async Task ShowAsync()
    {
        var service = services.GetRequiredService<IMainWindow>();
        var owner = service is IWindowProvider provider ? provider.GetOrCreateWindow() : (Window)service;
        var messages = new WinUIDialog(owner);
        using var session = manager.TryBeginBackupSession();
        if (session is null)
        {
            await messages.ShowMessageAsync(Strings.HistoryImport, Strings.HistoryImportBusy);
            return;
        }
        try
        {
            var picker = new FileOpenPicker(owner.AppWindow.Id);
            picker.FileTypeFilter.Add(".json");
            picker.FileTypeFilter.Add(".zip");
            var path = (await picker.PickSingleFileAsync())?.Path;
            if (path is null || owner.Content?.XamlRoot is not { } xamlRoot)
                return;
            using var scope = services.CreateScope();
            var viewModel = scope.ServiceProvider.GetRequiredService<HistoryImportViewModel>();
            var dialog = new HistoryImportDialog(viewModel, () => viewModel.InitializeAsync(path))
            { XamlRoot = xamlRoot };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(Strings.HistoryImport, string.Format(Strings.HistoryImportFailed, ex.Message));
        }
    }
}
