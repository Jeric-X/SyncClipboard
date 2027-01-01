using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class ServerConfigPage : Page
{
    private readonly ServerConfigViewModel _viewModel;
    private Window? _owner;

    public ServerConfigPage()
    {
        _viewModel = App.Current.Services.GetRequiredService<ServerConfigViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_owner is not null)
                _owner.VisibilityChanged -= WindowVisibilityChanged;
            _owner = App.Current.MainWindow;
            _owner.VisibilityChanged += WindowVisibilityChanged;
            UpdateVisibility(_owner.Visible);
        };
        Unloaded += (_, _) =>
        {
            if (_owner is not null)
            {
                _owner.VisibilityChanged -= WindowVisibilityChanged;
                _owner = null;
            }
            _viewModel.PageClosed();
        };
    }

    private void WindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args) =>
        UpdateVisibility(args.Visible);

    private async void EditPort(object _0, RoutedEventArgs _1)
    {
        var input = new NumberBox
        {
            Minimum = 1,
            Maximum = ushort.MaxValue,
            ValidationMode = NumberBoxValidationMode.Disabled,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Value = _viewModel.Port
        };
        var error = new TextBlock { Text = Strings.PortRangeIs, Visibility = Visibility.Collapsed };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Strings.EditPort,
            Content = new StackPanel { Spacing = 8, Children = { input, error } },
            PrimaryButtonText = Strings.Confirm,
            CloseButtonText = Strings.Cancel,
            DefaultButton = ContentDialogButton.Primary
        };
        TextBox? editor = null;
        dialog.Opened += (_, _) =>
        {
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(input) > 0 &&
                Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(input, 0) is FrameworkElement root)
                editor = root.FindName("InputBox") as TextBox;

            if (editor is not null)
            {
                editor.Focus(FocusState.Programmatic);
                editor.SelectAll();
            }
            else
            {
                input.Focus(FocusState.Programmatic);
            }
        };

        ushort port = 0;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = !ServerConfigViewModel.TryParsePort(editor?.Text ?? input.Text, out port);
            error.Visibility = args.Cancel ? Visibility.Visible : Visibility.Collapsed;
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            _viewModel.SavePort(port);
    }

    private void UpdateVisibility(bool visible)
    {
        if (visible)
            _viewModel.PageOpened(CopyAsync);
        else
            _viewModel.PageClosed();
    }

    private static Task CopyAsync(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        return Task.CompletedTask;
    }

    private async void SetCertificatePemPath(object sender, Microsoft.UI.Xaml.RoutedEventArgs _)
    {
        var fileName = await GetFileByPicker((Button)sender, ServerConfigViewModel.CertificatePemFileTypes);
        _viewModel.CertificatePemPath = fileName ?? _viewModel.CertificatePemPath;
    }

    private async void SetCertificatePemKeyPath(object sender, Microsoft.UI.Xaml.RoutedEventArgs _)
    {
        var fileName = await GetFileByPicker((Button)sender, ServerConfigViewModel.CertificatePemKeyFileTypes);
        _viewModel.CertificatePemKeyPath = fileName ?? _viewModel.CertificatePemKeyPath;
    }

    private async void SetCustomConfigurationFilePath(object sender, Microsoft.UI.Xaml.RoutedEventArgs _)
    {
        var fileName = await GetFileByPicker((Button)sender, ServerConfigViewModel.CustomConfigurationFileTypes);
        _viewModel.CustomConfigurationFilePath = fileName ?? _viewModel.CustomConfigurationFilePath;
    }

    private async Task<string?> GetFileByPicker(Button button, IEnumerable<string> types)
    {
        if (_owner is null)
            return null;

        button.IsEnabled = false;
        using ScopeGuard scropGuard = new(() => button.IsEnabled = true);

        var openPicker = new FileOpenPicker(_owner.AppWindow.Id)
        {
            ViewMode = PickerViewMode.List
        };
        types.ForEach(openPicker.FileTypeFilter.Add);
        openPicker.FileTypeFilter.Add("*");

        var file = await openPicker.PickSingleFileAsync();
        return file?.Path;
    }
}
