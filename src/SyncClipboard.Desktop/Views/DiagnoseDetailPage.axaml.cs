using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Navigation;
using SyncClipboard.Desktop.ViewModels;

namespace SyncClipboard.Desktop.Views;

public partial class DiagnoseDetailPage : UserControl
{
    private readonly DiagnoseDetailViewModel _viewModel;
    public DiagnoseDetailPage()
    {
        AddHandler(FAFrame.NavigatedToEvent, OnNavigatedTo, RoutingStrategies.Direct);
        AddHandler(FAFrame.NavigatedFromEvent, OnNavigatedFrom, RoutingStrategies.Direct);
        _viewModel = new DiagnoseDetailViewModel();
        DataContext = _viewModel;
        InitializeComponent();
    }

    private async void OnNavigatedTo(object? sender, FANavigationEventArgs e)
    {
        var type = e.Parameter as string;
        await _viewModel.Init(type!);
    }

    private void OnNavigatedFrom(object? sender, FANavigationEventArgs e)
    {
        _viewModel.Dispose();
    }
}
