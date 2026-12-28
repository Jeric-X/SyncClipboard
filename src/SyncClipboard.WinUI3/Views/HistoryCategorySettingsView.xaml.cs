using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryCategorySettingsView : UserControl
{
    public event Action<HistoryCategoryRequest>? ActionRequested;

    public HistoryCategorySettingsView() => InitializeComponent();

    private HistoryCategoryManagerViewModel? Model => DataContext as HistoryCategoryManagerViewModel;

    private void Action_Click(object sender, RoutedEventArgs _)
    {
        if (sender is Button { CommandParameter: HistoryCategoryRequest request })
            ActionRequested?.Invoke(request);
    }

    private void Visibility_Click(object sender, RoutedEventArgs _) => Model?.SaveLayout();

    private void Rows_DragItemsCompleted(ListViewBase _, DragItemsCompletedEventArgs _1) => Model?.SaveLayout();
}
