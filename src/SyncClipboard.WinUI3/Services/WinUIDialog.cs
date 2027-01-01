using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using System;
using System.Threading.Tasks;

namespace SyncClipboard.WinUI3.Services;

public class WinUIDialog : IMainWindowDialog
{
    private readonly Func<Window?> _windowProvider;

    public WinUIDialog() : this(static () => App.Current.MainWindow)
    {
    }

    public WinUIDialog(Window window) : this(() => window)
    {
    }

    public WinUIDialog(Func<Window?> windowProvider)
    {
        _windowProvider = windowProvider;
    }

    private Window? ResolveWindow() => _windowProvider();

    public async Task<bool> ShowConfirmationAsync(string title, string message)
    {
        if (ResolveWindow()?.Content?.XamlRoot is not { } root)
            return false;

        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = Strings.Confirm,
            SecondaryButtonText = Strings.Cancel,
            DefaultButton = ContentDialogButton.Secondary,
            XamlRoot = root
        };

        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        if (ResolveWindow()?.Content?.XamlRoot is not { } root)
            return;

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 480,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap
                }
            },
            PrimaryButtonText = Strings.Confirm,
            XamlRoot = root
        };

        await dialog.ShowAsync();
    }

    public async Task<bool?> ShowThreeButtonConfirmationAsync(string title, string message, string primaryText, string secondaryText, string closeText)
    {
        if (ResolveWindow()?.Content?.XamlRoot is not { } root)
            return null;

        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root
        };

        var result = await dialog.ShowAsync();

        return result switch
        {
            ContentDialogResult.Primary => true,
            ContentDialogResult.Secondary => false,
            _ => null
        };
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (ResolveWindow() is not { } window)
            return null;

        try
        {
            var folderPicker = new FolderPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                CommitButtonText = title
            };

            var folder = await folderPicker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Write(nameof(WinUIDialog), ex.ToString());
            await ShowMessageAsync(title, ex.Message);
            return null;
        }
    }
}
