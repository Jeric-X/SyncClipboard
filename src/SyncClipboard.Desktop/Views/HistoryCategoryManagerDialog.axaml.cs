using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Desktop.Utilities;
using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace SyncClipboard.Desktop.Views;

public sealed partial class HistoryCategoryManagerDialog : FAContentDialog
{
    private HistoryCategoriesViewModel Categories => (HistoryCategoriesViewModel)DataContext!;
    private ObservableCollection<HistoryCategoryRow> rows = [];

    public HistoryCategory? Target { get; private set; }
    public bool EditRequested { get; private set; }
    public bool DeleteRequested { get; private set; }

    protected override Type StyleKeyOverride => typeof(FAContentDialog);

    public HistoryCategoryManagerDialog() => InitializeComponent();

    public HistoryCategoryManagerDialog(HistoryCategoriesViewModel categories) : this()
    {
        DataContext = categories;
        rows = categories.CreateRows();
        _Rows.ItemsSource = rows;
        _Transfers.IsChecked = categories.ShowTransfersButton;
        UpdateHint();
        var drag = new HistoryCategoryDrag(_Rows, _Marker, _DragLabel, (from, to) =>
        {
            rows.Move(from, to);
            Save();
        });
        Closed += (_, _) => drag.Cancel();
    }

    private void Action_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;
        Target = (button.DataContext as HistoryCategoryRow)?.Option.Custom;
        DeleteRequested = button.Tag is "Delete";
        EditRequested = !DeleteRequested;
        Hide();
    }

    private void Visibility_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: HistoryCategoryRow row } check)
            row.IsShown = check.IsChecked == true;
        Save();
    }

    private void UpdateHint() => _Fallback.IsVisible = !rows.Any(row => row.IsShown);

    private void Save()
    {
        try
        {
            Categories.SaveLayout(rows, _Transfers.IsChecked == true);
            _Error.IsVisible = false;
        }
        catch (Exception ex)
        {
            rows = Categories.CreateRows();
            _Rows.ItemsSource = rows;
            _Transfers.IsChecked = Categories.ShowTransfersButton;
            _Error.Text = ex.Message;
            _Error.IsVisible = true;
        }
        UpdateHint();
    }
}
