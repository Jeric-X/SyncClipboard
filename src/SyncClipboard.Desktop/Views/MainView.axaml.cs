using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.Desktop.Views;

public partial class MainView : UserControl
{
    private readonly MainViewModel _viewModel;
    private readonly ConfigManager _config;

    public MainView()
    {
        _viewModel = App.Current.Services.GetRequiredService<MainViewModel>();
        _config = App.Current.Services.GetRequiredService<ConfigManager>();

        UpdateDiagnosePage(_config.GetConfig<ProgramConfig>());

        DataContext = _viewModel;
        InitializeComponent();

        _MenuList.SelectedIndex = 0;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _config.ConfigChanged -= HandleConfigChanged;
        _config.ConfigChanged += HandleConfigChanged;
        UpdateDiagnosePage(_config.GetConfig<ProgramConfig>());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _config.ConfigChanged -= HandleConfigChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void HandleConfigChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            UpdateDiagnosePage(_config.GetConfig<ProgramConfig>());
        }
        else
        {
            Dispatcher.UIThread.Post(() => UpdateDiagnosePage(_config.GetConfig<ProgramConfig>()));
        }
    }

    private void UpdateDiagnosePage(ProgramConfig config)
    {
        if (config.DiagnoseMode is true)
        {
            if (_viewModel.MainWindowPage.Contains(PageDefinition.Diagnose) is false)
            {
                _viewModel.MainWindowPage.Add(PageDefinition.Diagnose);
            }
        }
        else
        {
            _viewModel.MainWindowPage.Remove(PageDefinition.Diagnose);
        }
    }

    internal void CleanupBeforeClose()
    {
        _config.ConfigChanged -= HandleConfigChanged;
        if (SettingContentFrame.Content is not null)
        {
            SettingContentFrame.Navigate(typeof(UserControl));
            SettingContentFrame.Content = null;
        }
        SettingContentFrame.BackStack.Clear();
    }

    internal void NavigateTo(
        PageDefinition page,
        FASlideNavigationTransitionEffect effect = FASlideNavigationTransitionEffect.FromBottom,
        object? parameter = null)
    {
        string pageName = "SyncClipboard.Desktop.Views." + page.Name + "Page";
        Type? pageType = Type.GetType(pageName);
        SettingContentFrame.Navigate(pageType, parameter, new FASlideNavigationTransitionInfo { Effect = effect });
        _ScrollViewer.ScrollToHome();
    }

    private void BreadcrumbBar_ItemClicked(FABreadcrumbBar _, FABreadcrumbBarItemClickedEventArgs args)
    {
        _viewModel.BreadcrumbBarClicked(args.Index);
    }

    private void ListView_SelectionChanged(object sender, SelectionChangedEventArgs _)
    {
        var selectedItem = ((ListBox)sender).SelectedItem;
        var page = (PageDefinition)selectedItem!;

        NavigateTo(page);

        _viewModel.BreadcrumbList.Clear();
        _viewModel.BreadcrumbList.Add(page);
    }

    internal void DispableScrollViewer()
    {
        //_ScrollViewer.IsEnabled = false;
        _ScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
    }

    internal void EnableScrollViewer()
    {
        _ScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
    }
}
