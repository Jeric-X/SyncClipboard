using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Moq;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Test.WinUI3.App;
using SyncClipboard.WinUI3;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SyncClipboard.Test.WinUI3.TrayIcon;

[TestClass]
public class TrayIconContextMenuTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task MenuCanBePreparedBeforeTrayRegistration()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("WinUI needs Windows.");
            return;
        }
        await UITestProcess.RunAsync(CheckMenuAsync, TestContext.CancellationTokenSource.Token);
    }

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    private static Task CheckMenuAsync()
    {
        var services = AppServices.ConfigureServices(DispatcherQueue.GetForCurrentThread());
        services.AddSingleton(Mock.Of<ILogger>());
        using var provider = services.BuildServiceProvider();
        var menu = provider.GetRequiredService<IContextMenu>();
        var icon = provider.GetRequiredService<TaskbarIcon>();
        var toggle = new ToggleMenuItem("Sync", false);
        menu.AddMenuItemGroup([new("Settings"), toggle]);
        toggle.Checked = true;
        Assert.IsNull(icon.ContextFlyout);

        if (GetShellWindow() == 0)
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => icon.ForceCreate(false));
            menu.AddMenuItemGroup([new("Exit")]);
            Assert.IsNull(icon.ContextFlyout);
            Assert.AreNotEqual(0, icon.TrayIcon.MessageWindow.Handle);
            return Task.CompletedTask;
        }

        icon.ForceCreate(false);
        var clicks = 0;
        menu.AddMenuItemGroup([new("Exit", () => clicks++)]);
        icon.TrayIcon.Remove();
        icon.ForceCreate(false);

        // SecondWindow displays an internal copy, not the source ContextFlyout.
        var property = typeof(TaskbarIcon).GetProperty("ContextMenuFlyout", BindingFlags.Instance | BindingFlags.NonPublic);
        var flyout = property?.GetValue(icon) as MenuFlyout;
        Assert.IsNotNull(flyout);
        var items = flyout.Items.Where(item => item.Visibility == Visibility.Visible).ToArray();
        Assert.AreEqual(4, items.Length);
        Assert.AreEqual("Settings", ((MenuFlyoutItem)items[0]).Text);
        var sync = (ToggleMenuFlyoutItem)items[1];
        Assert.IsTrue(sync.IsChecked);
        sync.Command.Execute(null);
        Assert.IsFalse(toggle.Checked);
        Assert.IsFalse(sync.IsChecked);
        Assert.IsInstanceOfType<MenuFlyoutSeparator>(items[2]);
        var exit = (MenuFlyoutItem)items[3];
        Assert.AreEqual("Exit", exit.Text);
        exit.Command.Execute(null);
        Assert.AreEqual(1, clicks);
        return Task.CompletedTask;
    }
}
