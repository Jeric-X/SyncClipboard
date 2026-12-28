using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Desktop.Views;

public partial class HistorySettingPage : UserControl
{
    public HistorySettingPage()
    {
        InitializeComponent();
        DataContext = App.Current.Services.GetRequiredService<HistorySettingViewModel>();
    }
}
