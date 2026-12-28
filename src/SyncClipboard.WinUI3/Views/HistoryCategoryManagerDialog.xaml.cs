using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryCategoryManagerDialog : ContentDialog
{
    public HistoryCategoryManagerViewModel Model { get; }

    public HistoryCategoryManagerDialog(HistoryCategoryManagerViewModel model)
    {
        Model = model;
        InitializeComponent();
        DataContext = model;
    }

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

    private void Action_Click(object sender, RoutedEventArgs _)
    {
        if (sender is Button { CommandParameter: HistoryCategoryRequest request })
        {
            Model.Next = request;
            Hide();
        }
    }

    private void Visibility_Click(object sender, RoutedEventArgs _) => Model.SaveLayout();

    private void Rows_DragItemsCompleted(ListViewBase _, DragItemsCompletedEventArgs _1) => Model.SaveLayout();
}
