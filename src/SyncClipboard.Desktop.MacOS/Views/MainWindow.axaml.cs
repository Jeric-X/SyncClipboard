using AppKit;
using Avalonia.Controls;
using SyncClipboard.Desktop.MacOS.Utilities;

namespace SyncClipboard.Desktop.MacOS.Views;

public class MainWindow : Desktop.Views.MainWindow
{
    protected override bool HideOnClose => false;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel || !IsVisible)
        {
            this.RemoveWindow();
        }
    }

    protected override void ShowMainWindow()
    {
        this.AddWindow();
        this.FocusMenuBar();
        base.ShowMainWindow();
    }

    protected override void MinimizeWindow()
    {
        NSApplication.SharedApplication.MainWindow.Miniaturize(NSApplication.SharedApplication);
    }
}
