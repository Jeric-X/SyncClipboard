using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Desktop.Views;

public partial class EncryptionSettingsPage : UserControl
{
    private readonly SyncSettingViewModel _viewModel;

    public EncryptionSettingsPage() : this(App.Current.Services.GetRequiredService<SyncSettingViewModel>()) { }

    internal EncryptionSettingsPage(SyncSettingViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        AttachedToVisualTree += (_, _) =>
        {
            _viewModel.ClearEncryptionInput += ClearEncryptionInput;
            _viewModel.CheckEncryptionOnEntry();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _viewModel.ClearEncryptionInput -= ClearEncryptionInput;
            _viewModel.CancelStorageResetCommand.Execute(null);
            ClearEncryptionInput();
        };
    }

    private void ClearEncryptionInput()
    {
        EncryptionPassword.Text = string.Empty;
        EncryptionConfirmation.Text = string.Empty;
        RememberEncryptionKey.IsChecked = false;
    }

    private void EncryptionPasswordKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (!IsLoaded || !_viewModel.HasSelectedAccount || e.Key != Avalonia.Input.Key.Enter)
            return;
        e.Handled = true;
        if (sender == EncryptionPassword && _viewModel.EncryptionSettings.ConfirmPassword)
            EncryptionConfirmation.Focus();
        else
            SubmitEncryptionPassword(sender, e);
    }

    private async void SubmitEncryptionPassword(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!IsLoaded || !_viewModel.HasSelectedAccount || !IsEffectivelyVisible)
            return;
        var password = EncryptionPassword.Text ?? string.Empty;
        var confirmation = EncryptionConfirmation.Text ?? string.Empty;
        bool remember = RememberEncryptionKey.IsChecked == true;
        await _viewModel.SubmitEncryptionPasswordAsync(password, confirmation, remember);
    }
}
