using Avalonia.Controls;
using Avalonia.Interactivity;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.Desktop.Views;

public sealed partial class HistoryShortcutSettingsView : UserControl
{
    public event Action<HistoryShortcutSetting>? EditRequested;
    public event Action<HistoryShortcutSetting?>? ResetRequested;

    public HistoryShortcutSettingsView() => InitializeComponent();

    private void EditShortcutClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: HistoryShortcutSetting setting })
            EditRequested?.Invoke(setting);
    }

    private void ResetShortcutClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: HistoryShortcutSetting setting })
            ResetRequested?.Invoke(setting);
    }

    private void ResetAllClick(object? sender, RoutedEventArgs e) => ResetRequested?.Invoke(null);
}
