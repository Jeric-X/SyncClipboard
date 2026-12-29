using Avalonia.Controls;
using Avalonia.Interactivity;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Desktop.Utilities;
using System;

namespace SyncClipboard.Desktop.Views;

public sealed partial class HistoryCategorySettingsView : UserControl
{
    public event Action<HistoryCategoryRequest>? ActionRequested;

    public HistoryCategorySettingsView()
    {
        InitializeComponent();
        var drag = new HistoryCategoryDrag(_Rows, _Marker, _DragLabel, (from, to) =>
        {
            if (DataContext is not HistoryCategoryManagerViewModel model)
                return;
            model.Rows.Move(from, to);
            model.SaveLayout();
        });
        DataContextChanged += (_, _) => drag.Cancel();
        DetachedFromVisualTree += (_, _) => drag.Cancel();
    }

    private void Action_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: HistoryCategoryRequest request })
            ActionRequested?.Invoke(request);
    }

    private void Visibility_Click(object? sender, RoutedEventArgs e) =>
        (DataContext as HistoryCategoryManagerViewModel)?.SaveLayout();
}
