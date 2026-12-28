using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryCategoryManagerDialog : ContentDialog
{
    private readonly HistoryCategoriesViewModel categories;
    private ObservableCollection<HistoryCategoryRow> rows;

    public HistoryCategory? Target { get; private set; }
    public bool EditRequested { get; private set; }
    public bool DeleteRequested { get; private set; }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("BackgroundElement") is FrameworkElement background)
            background.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (GetTemplateChild("Title") is ContentControl title)
        {
            title.HorizontalAlignment = HorizontalAlignment.Stretch;
            title.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        }
    }

    public HistoryCategoryManagerDialog(HistoryCategoriesViewModel categories)
    {
        this.categories = categories;
        rows = categories.CreateRows();
        InitializeComponent();
        _Rows.ItemsSource = rows;
        _Transfers.IsChecked = categories.ShowTransfersButton;
        UpdateHint();
    }

    private void Action_Click(object sender, RoutedEventArgs _)
    {
        if (sender is not Button button)
            return;
        Target = (button.DataContext as HistoryCategoryRow)?.Option.Custom;
        DeleteRequested = button.Tag is "Delete";
        EditRequested = !DeleteRequested;
        Hide();
    }

    private void Visibility_Click(object sender, RoutedEventArgs _)
    {
        if (sender is CheckBox { DataContext: HistoryCategoryRow row } check)
            row.IsShown = check.IsChecked == true;
        Save();
    }

    private void Rows_DragItemsCompleted(ListViewBase _, DragItemsCompletedEventArgs _1) => Save();

    private void UpdateHint() => _Fallback.Visibility = rows.Any(row => row.IsShown) ? Visibility.Collapsed : Visibility.Visible;

    private void Save()
    {
        try
        {
            categories.SaveLayout(rows, _Transfers.IsChecked == true);
            _Error.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            rows = categories.CreateRows();
            _Rows.ItemsSource = rows;
            _Transfers.IsChecked = categories.ShowTransfersButton;
            _Error.Text = ex.Message;
            _Error.Visibility = Visibility.Visible;
        }
        UpdateHint();
    }
}
