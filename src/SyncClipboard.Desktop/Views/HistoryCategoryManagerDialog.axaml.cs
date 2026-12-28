using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Desktop.Utilities;
using System;

namespace SyncClipboard.Desktop.Views;

public sealed partial class HistoryCategoryManagerDialog : FAContentDialog
{
    private HistoryCategoryManagerViewModel Model => (HistoryCategoryManagerViewModel)DataContext!;
    protected override Type StyleKeyOverride => typeof(FAContentDialog);

    public HistoryCategoryManagerDialog() => InitializeComponent();

    public HistoryCategoryManagerDialog(HistoryCategoryManagerViewModel model) : this()
    {
        DataContext = model;
        var drag = new HistoryCategoryDrag(_Rows, _Marker, _DragLabel, (from, to) =>
        {
            model.Rows.Move(from, to);
            model.SaveLayout();
        });
        Closed += (_, _) => drag.Cancel();
    }

    private void Action_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: HistoryCategoryRequest request })
        {
            Model.Next = request;
            Hide();
        }
    }

    private void Visibility_Click(object? sender, RoutedEventArgs e) => Model.SaveLayout();
}
