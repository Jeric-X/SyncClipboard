using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using System;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.Services;

public class AvaloniaDialog : IMainWindowDialog
{
    private readonly Window? _window;
    private readonly Func<Window?>? _windowProvider;

    public AvaloniaDialog()
    {
    }

    public AvaloniaDialog(Window window)
    {
        _window = window;
    }

    public AvaloniaDialog(Func<Window?> windowProvider)
    {
        _windowProvider = windowProvider;
    }

    private Window? ResolveWindow() => _window ?? _windowProvider?.Invoke();

    public async Task<bool> ShowConfirmationAsync(string title, string message)
    {
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = Strings.Confirm,
            SecondaryButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Secondary,
        };

        var window = ResolveWindow();
        var result = window != null
            ? await dialog.ShowAsync(window)
            : await dialog.ShowAsync();
        return result == FAContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = Strings.Confirm,
        };

        var window = ResolveWindow();
        if (window != null)
        {
            await dialog.ShowAsync(window);
        }
        else
        {
            await dialog.ShowAsync();
        }
    }

    public async Task<bool?> ShowThreeButtonConfirmationAsync(string title, string message, string primaryText, string secondaryText, string closeText)
    {
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
            CloseButtonText = closeText,
            DefaultButton = FAContentDialogButton.Primary,
        };

        var window = ResolveWindow();
        var result = window != null
            ? await dialog.ShowAsync(window)
            : await dialog.ShowAsync();

        return result switch
        {
            FAContentDialogResult.Primary => true,
            FAContentDialogResult.Secondary => false,
            _ => null
        };
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var window = ResolveWindow()
            ?? (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null)
        {
            return null;
        }

        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        return folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }
}
