using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Desktop.Views;

public partial class ServerConfigPage : UserControl
{
    private readonly ServerConfigViewModel _viewModel;
    private TopLevel? _owner;

    public ServerConfigPage()
    {
        InitializeComponent();
        _viewModel = App.Current.Services.GetRequiredService<ServerConfigViewModel>();
        DataContext = _viewModel;
        Loaded += (_, _) =>
        {
            _owner = TopLevel.GetTopLevel(this);
            _owner?.PropertyChanged += OwnerChanged;
            UpdateVisibility();
        };
        Unloaded += (_, _) =>
        {
            _owner?.PropertyChanged -= OwnerChanged;
            _owner = null;
            _viewModel.PageClosed();
        };
    }

    private void OwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty)
            UpdateVisibility();
    }

    private void PortLostFocus(object? sender, FocusChangedEventArgs e) => _viewModel.SavePort();

    private void PortKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.SavePort();
            e.Handled = true;
        }
    }

    private void UpdateVisibility()
    {
        if (_owner is { IsVisible: true, Clipboard: { } clipboard })
            _viewModel.PageOpened(text => clipboard.SetTextAsync(text));
        else
            _viewModel.PageClosed();
    }

    private async Task<string?> GetFileByPicker(Button button, IEnumerable<string> types)
    {
        button.IsEnabled = false;
        using ScopeGuard scopeGuard = new(() => button.IsEnabled = true);

        var filePickerOpenOption = new FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter = [new(string.Join(',', types.Select(type => type[1..]))) { Patterns = types.ToList() }, new("All") { Patterns = ["*"] }]
        };

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return null;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(filePickerOpenOption);
        if (files is null || !files.Any())
        {
            return null;
        }

        return files[0].Path.LocalPath;
    }

    private async void SetCertificatePemPath(object sender, Avalonia.Interactivity.RoutedEventArgs _)
    {
        var fileName = await GetFileByPicker((Button)sender, ServerConfigViewModel.CertificatePemFileTypes);
        _viewModel.CertificatePemPath = fileName ?? _viewModel.CertificatePemPath;
    }

    private async void SetCertificatePemKeyPath(object sender, Avalonia.Interactivity.RoutedEventArgs _)
    {
        var fileName = await GetFileByPicker((Button)sender, ServerConfigViewModel.CertificatePemKeyFileTypes);
        _viewModel.CertificatePemKeyPath = fileName ?? _viewModel.CertificatePemKeyPath;
    }

    private async void SetCustomConfigurationFilePath(object sender, Avalonia.Interactivity.RoutedEventArgs _)
    {
        var fileName = await GetFileByPicker((Button)sender, ServerConfigViewModel.CustomConfigurationFileTypes);
        _viewModel.CustomConfigurationFilePath = fileName ?? _viewModel.CustomConfigurationFilePath;
    }
}
