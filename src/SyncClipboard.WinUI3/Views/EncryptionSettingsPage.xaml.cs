using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class EncryptionSettingsPage : Page
{
    private readonly SyncSettingViewModel _viewModel = App.Current.Services.GetRequiredService<SyncSettingViewModel>();

    public EncryptionSettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _viewModel.ClearEncryptionInput += ClearEncryptionInput;
            _viewModel.CheckEncryptionOnEntry();
        };
        Unloaded += (_, _) =>
        {
            _viewModel.ClearEncryptionInput -= ClearEncryptionInput;
            _viewModel.CancelStorageResetCommand.Execute(null);
            ClearEncryptionInput();
        };
    }

    private void ClearEncryptionInput()
    {
        EncryptionPassword.Password = string.Empty;
        EncryptionConfirmation.Password = string.Empty;
        RememberEncryptionKey.IsChecked = false;
    }

    private void EncryptionPasswordKeyDown(object? sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter || !IsLoaded || !_viewModel.HasSelectedAccount)
            return;
        e.Handled = true;
        if (sender == EncryptionPassword && _viewModel.EncryptionSettings.ConfirmPassword)
            EncryptionConfirmation.Focus(FocusState.Keyboard);
        else
            SubmitEncryptionPassword(sender, e);
    }

    private async void SubmitEncryptionPassword(object? _0, RoutedEventArgs _1)
    {
        if (!IsLoaded || !_viewModel.HasSelectedAccount)
            return;

        await _viewModel.SubmitEncryptionPasswordAsync(
            EncryptionPassword.Password, EncryptionConfirmation.Password, RememberEncryptionKey.IsChecked == true);
    }
}
