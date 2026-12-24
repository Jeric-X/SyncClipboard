using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.I18n;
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

    private async void EditPort(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_owner is not { } owner)
            return;

        var input = new NumericUpDown
        {
            Minimum = 1,
            Maximum = ushort.MaxValue,
            Increment = 1,
            ParsingNumberStyle = System.Globalization.NumberStyles.Integer,
            Value = _viewModel.Port
        };
        var error = new TextBlock { Text = Strings.PortRangeIs, IsVisible = false };
        var dialog = new FAContentDialog
        {
            Title = Strings.EditPort,
            Content = new StackPanel { Spacing = 8, Children = { input, error } },
            PrimaryButtonText = Strings.Confirm,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary
        };

        // NumericUpDown replaces invalid input with the last valid prefix on focus loss.
        string? draft = null;
        input.LosingFocus += (_, _) => draft = input.Text;
        input.LostFocus += (_, _) => input.Text = draft;
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            var editor = input.FindDescendantOfType<TextBox>();
            editor?.Focus();
            editor?.SelectAll();
        });

        input.PropertyChanged += (control, args) =>
        {
            if (args.Property != NumericUpDown.TextProperty)
                return;

            dialog.IsPrimaryButtonEnabled = ServerConfigViewModel.TryParsePort(input.Text, out _);
            error.IsVisible = !dialog.IsPrimaryButtonEnabled;
        };
        if (await dialog.ShowAsync(owner) == FAContentDialogResult.Primary &&
            ServerConfigViewModel.TryParsePort(input.Text, out var port))
            _viewModel.SavePort(port);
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
