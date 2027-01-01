using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.ViewModels;
using System;
using System.Linq;

namespace SyncClipboard.Desktop.Views;

public partial class MainWindow : Window, IMainWindow
{
    private readonly MainViewModel _viewModel;
    public MainWindow()
    {
        _viewModel = App.Current.Services.GetRequiredService<MainViewModel>();
        if (OperatingSystem.IsLinux() is false)
        {
            this.ExtendClientAreaToDecorationsHint = true;
        }
        InitializeComponent();
        Height = _viewModel.Height;
        Width = _viewModel.Width;
    }

    protected virtual bool HideOnClose => false;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _viewModel.Height = (int)Height;
        _viewModel.Width = (int)Width;
        if (e.CloseReason != WindowCloseReason.ApplicationShutdown && e.CloseReason != WindowCloseReason.OSShutdown)
        {
            if (HideOnClose)
            {
                this.Hide();
                e.Cancel = true;
                return;
            }

            if (GetActiveDialog() is not null)
            {
                e.Cancel = true;
                return;
            }
        }

        _MainView.CleanupBeforeClose();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        DataContext = null;
        Content = null;
        base.OnClosed(e);
    }

    internal void NavigateTo(
        PageDefinition page,
        FASlideNavigationTransitionEffect effect = FASlideNavigationTransitionEffect.FromBottom,
        object? parameter = null)
    {
        _MainView.NavigateTo(page, effect, parameter);
    }

    public void NavigateTo(PageDefinition page, NavigationTransitionEffect effect, object? para = null)
    {
        FASlideNavigationTransitionEffect platformEffect = effect switch
        {
            NavigationTransitionEffect.FromBottom => FASlideNavigationTransitionEffect.FromBottom,
            NavigationTransitionEffect.FromLeft => FASlideNavigationTransitionEffect.FromLeft,
            NavigationTransitionEffect.FromRight => FASlideNavigationTransitionEffect.FromRight,
            NavigationTransitionEffect.FromTop => FASlideNavigationTransitionEffect.FromTop,
            _ => throw new NotImplementedException()
        };
        _MainView.NavigateTo(page, platformEffect, para);
    }

    public void OpenPage(PageDefinition page, object? para)
    {
        void action()
        {
            this.ShowMainWindow();
            var index = _viewModel.MainWindowPage.IndexOf(page);
            if (index != -1)
            {
                _MainView._MenuList.SelectedIndex = _viewModel.MainWindowPage.IndexOf(page);
            }
        }
        RunOnMainThread(action);
    }

    public void NavigateToLastLevel()
    {
        _viewModel.NavigateToLastLevel();
    }

    public void NavigateToNextLevel(PageDefinition page, object? para = null)
    {
        _viewModel.NavigateToNextLevel(page, para);
    }

    internal void DispableScrollViewer()
    {
        _MainView.DispableScrollViewer();
    }

    internal void EnableScrollViewer()
    {
        _MainView.EnableScrollViewer();
    }

    protected virtual void ShowMainWindow()
    {
        this.Show();
        this.Activate();
    }

    private void RunOnMainThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.InvokeAsync(action);
        }
    }

    void IMainWindow.Show()
    {
        RunOnMainThread(ShowMainWindow);
    }

    [RelayCommand]
    private void CloseWindow() => this.Close();

    [RelayCommand]
    protected virtual void MinimizeWindow() => WindowState = WindowState.Minimized;

    private FAContentDialog? GetActiveDialog() =>
        OverlayLayer.GetOverlayLayer(_MainView)?.GetVisualDescendants()
            .OfType<FAContentDialog>()
            .LastOrDefault(static dialog => dialog.IsEffectivelyVisible);

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        var dialog = GetActiveDialog();
        // A focused dialog handles Escape on KeyUp. Some message dialogs leave focus on the page.
        if (dialog?.IsKeyboardFocusWithin == true)
            return;

        if (dialog is not null)
            dialog.Hide();
        else
            Close();

        e.Handled = true;
    }
}
