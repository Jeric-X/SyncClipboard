using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Desktop.Views;

public partial class SyncSettingPage : UserControl
{
    private readonly SyncSettingViewModel _viewModel;

    public SyncSettingPage() : this(App.Current.Services.GetRequiredService<SyncSettingViewModel>()) { }

    internal SyncSettingPage(SyncSettingViewModel viewModel)
    {
        this.InitializeComponent();
        _viewModel = viewModel;
        this.DataContext = _viewModel;
        AttachedToVisualTree += (_, _) =>
        {
            _viewModel.CheckEncryptionOnEntry();
            _viewModel.ActivateNetworkAccountSwitchStatus();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _viewModel.DeactivateNetworkAccountSwitchStatus();
        };
    }
}
