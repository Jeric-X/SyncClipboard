using CommunityToolkit.WinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Moq;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.WinUI3.App;
using SyncClipboard.WinUI3.Interfaces;
using SyncClipboard.WinUI3.Utilities;
using Windows.Graphics;

namespace SyncClipboard.Test.WinUI3.History;

[TestClass]
[DoNotParallelize]
public class HistoryWindowHostTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task HotkeysAndDialogsDoNotCreateUserWindows()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI 窗口测试需要 Windows。");

        await UITestProcess.RunAsync(CheckHostsAsync, TestContext.CancellationTokenSource.Token);
    }

    private static Task CheckHostsAsync()
    {
        using var fixture = new HistoryControlsFixture();
        fixture.ViewModel.Attach(Mock.Of<IHistoryWindow>());
        var services = AppCore.Current.Services;
        _ = services.GetRequiredService<INativeHotkeyRegistry>();
        _ = services.GetRequiredService<IMainWindowDialog>();
        _ = services.GetRequiredKeyedService<IMainWindowDialog>("HistoryWindow");
        var main = (MainWindowHost)services.GetRequiredService<IMainWindow>();
        var history = services.GetRequiredService<IHistoryWindow>();

        main.NavigateToLastLevel();
        history.Hide();
        Assert.IsFalse(history.IsVisible);
        Assert.IsNull(history.GetNativeWindowInfo());
        Assert.IsFalse(history.GetScrollViewMetrics(out _, out _, out _));
        Assert.IsNull(((IWindowProvider)history).CurrentWindow);
        Assert.IsNull(main.CurrentWindow);
        Assert.IsFalse(main.HostWindow.Visible);
        services.GetRequiredService<ConfigManager>().SetConfig(new ProgramConfig { Theme = "Dark" });
        Assert.AreEqual(ElementTheme.Dark, ((Grid)main.HostWindow.Content).RequestedTheme);
        return Task.CompletedTask;
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task HiddenHistoryWaitsForModalOperationAndRestoresPositionAndScroll()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI 窗口测试需要 Windows。");

        await UITestProcess.RunAsync(CheckReopenAsync, TestContext.CancellationTokenSource.Token);
    }

    private static async Task CheckReopenAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var services = AppCore.Current.Services;
        _ = services.GetRequiredService<IMainWindow>();
        var config = services.GetRequiredService<ConfigManager>();
        config.SetConfig(new PerformanceConfig { HistoryWindowIdleCloseSeconds = 1 });
        Application.Current.Resources["IconToggleButtonStyle"] = new Style(typeof(ToggleButton));
        var model = fixture.ViewModel;
        // 使用内存记录，跳过历史数据库加载。
        model.Attach(Mock.Of<IHistoryWindow>());
        var history = services.GetRequiredService<IHistoryWindow>();
        model.Attach(history);
        model.CloseWhenLostFocus = false;
        var provider = (IWindowProvider)history;
        var first = provider.GetOrCreateWindow();
        first.AppWindow.Move(new PointInt32(-32000, -32000));
        history.Show(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var list = (ListView)((FrameworkElement)first.Content).FindName("_ListView");
        while (!list.IsLoaded)
            await Task.Delay(10, timeout.Token);
        for (int i = 0; i < 40; i++)
        {
            model.Browser.Rows.Mutable.Add(new HistoryRecordVM(new HistoryRecord
            {
                Type = ProfileType.Text,
                Hash = i.ToString("X64"),
                Text = $"记录 {i}"
            }));
        }
        list.UpdateLayout();
        var scroll = list.FindDescendant<ScrollViewer>();
        Assert.IsNotNull(scroll);
        scroll.ChangeView(null, 150, null, disableAnimation: true);
        while (scroll.VerticalOffset == 0)
            await Task.Delay(10, timeout.Token);

        first.Close();
        Assert.IsFalse(history.IsVisible);
        config.SetConfig(new PerformanceConfig { HistoryWindowIdleCloseSeconds = 0 });
        await Task.Delay(1200, timeout.Token);
        Assert.AreSame(first, provider.CurrentWindow);
        var position = first.AppWindow.Position;
        var offset = scroll.VerticalOffset;
        using (model.HoldForModalOperation())
        {
            config.SetConfig(new PerformanceConfig { HistoryWindowIdleCloseSeconds = 1 });
            await Task.Delay(1300, timeout.Token);
            Assert.AreSame(first, provider.CurrentWindow);
        }
        while (provider.CurrentWindow is not null)
            await Task.Delay(10, timeout.Token);

        history.Show(true);
        var reopened = provider.CurrentWindow;
        Assert.IsNotNull(reopened);
        Assert.AreNotSame(first, reopened);
        Assert.AreEqual(position, reopened.AppWindow.Position);
        while (!history.GetScrollViewMetrics(out var current, out _, out _) || Math.Abs(current - offset) > 1)
            await Task.Delay(10, timeout.Token);
    }
}
