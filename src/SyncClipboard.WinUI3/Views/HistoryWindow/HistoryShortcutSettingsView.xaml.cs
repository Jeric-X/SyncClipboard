using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryShortcutSettingsView : UserControl
{
    public event Action<HistoryShortcutSetting>? EditRequested;
    public event Action<HistoryShortcutSetting?>? ResetRequested;

    public HistoryShortcutSettingsView() => InitializeComponent();

    private void EditShortcutClick(object sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryShortcutSetting setting })
            EditRequested?.Invoke(setting);
    }

    private void ResetShortcutClick(object sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryShortcutSetting setting })
            ResetRequested?.Invoke(setting);
    }

    private void ResetAllClick(object _, RoutedEventArgs _1) => ResetRequested?.Invoke(null);
}
