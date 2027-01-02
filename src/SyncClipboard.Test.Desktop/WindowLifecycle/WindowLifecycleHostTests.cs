using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Desktop;
using SyncClipboard.Desktop.Controls;
using SyncClipboard.Desktop.Utilities;
using SyncClipboard.Desktop.Views;
using System.Reflection;
using DesktopApp = SyncClipboard.Desktop.App;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Desktop.WindowLifecycle;

[TestClass]
[DoNotParallelize]
public class WindowLifecycleHostTests
{
    public TestContext TestContext { get; set; } = null!;

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    [TestMethod]
    public async Task HistoryWindowHost_LazyCreation_HideCancelsAndIdleClosesWithSavedPosition()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(WindowLifecycleHostTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var created = new List<TestHistoryWindow>();
            var host = new HistoryWindowHost(
                fixture.ViewModel,
                fixture.Logger.Object,
                null,
                (vm, logger) =>
                {
                    var window = new TestHistoryWindow(vm, logger) { Width = 800, Height = 600 };
                    created.Add(window);
                    return window;
                },
                idleCloseDelay: TimeSpan.FromMilliseconds(350));
            fixture.AttachWindow(host);

            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.IsEmpty(created);
                Assert.IsNull(host.CurrentWindow);
                Assert.IsFalse(host.IsVisible);
                Assert.IsFalse(host.IsActive);
                Assert.IsFalse(host.IsEditingSearch);
                Assert.AreEqual(1, host.GalleryColumnCount);
                Assert.IsNull(host.GetNativeWindowInfo());
                Assert.IsEmpty(host.GetVisibleHistoryRecords());
                Assert.IsFalse(host.GetScrollViewMetrics(out var offsetY, out var viewport, out var extent));
                Assert.AreEqual(0, offsetY);
                Assert.AreEqual(0, viewport);
                Assert.AreEqual(0, extent);
                Assert.IsNull(host.GetPrefetchItemCount(0, 100));

                // 未创建窗口时，交互转发应安全空操作且不提前建窗。
                host.FocusSearch();
                host.ShowTagPicker();
                host.ShowTitleEditor();
                host.NavigateTagFilter(true);
                host.NavigateTagFilterVertically(true);
                host.ToggleTagBarExpanded();
                host.ScrollToTop();
                host.ScrollToSelectedItem();
                host.SetTopmost(true);
                Assert.IsEmpty(created);

                // 通过 ViewModel.SwitchVisible 显示并创建窗口，再隐藏后应立即隐藏并启动空闲关闭。
                fixture.ViewModel.SwitchVisible();
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(1, created);
                var first = created[0];
                Assert.AreSame(first, host.CurrentWindow);
                Assert.IsTrue(first.IsVisible);

                first.Position = new PixelPoint(123, 234);
                fixture.ViewModel.SwitchVisible();
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(first.IsVisible);
                Assert.AreSame(first, host.CurrentWindow);

                // 空闲超时前再次显示应取消关闭并复用同一窗口实例。
                await Task.Delay(25, token);
                fixture.ViewModel.SwitchVisible();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(450, token);
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(1, created);
                Assert.AreSame(first, host.CurrentWindow);
                Assert.IsTrue(first.IsVisible);

                // 隐藏并超过空闲时长后应真正关闭窗口并清空 CurrentWindow。
                first.Position = new PixelPoint(321, 432);
                fixture.ViewModel.SwitchVisible();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(550, token);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(host.CurrentWindow);
                Assert.IsTrue(first.AllowClose);
                Assert.IsTrue(first.WasClosed);

                // 再次显示时重建窗口并恢复上次保存的位置。
                fixture.ViewModel.SwitchVisible();
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(2, created);
                var second = created[1];
                Assert.AreNotSame(first, second);
                Assert.AreSame(second, host.CurrentWindow);
                Assert.AreEqual(WindowStartupLocation.Manual, second.WindowStartupLocation);
                Assert.AreEqual(new PixelPoint(321, 432), second.Position);
            }
            finally
            {
                if (host.CurrentWindow is HistoryWindow remaining)
                {
                    remaining.AllowClose = true;
                    remaining.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            Assert.IsNull(host.CurrentWindow);
            return true;
        }, token);
    }

    [TestMethod]
    public async Task HistoryWindowHost_DefersIdleCloseWhileModalOperationIsActive_ThenClosesAfterModalEnds()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(WindowLifecycleHostTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var host = new HistoryWindowHost(
                fixture.ViewModel,
                fixture.Logger.Object,
                null,
                (vm, logger) => new TestHistoryWindow(vm, logger) { Width = 800, Height = 600 },
                idleCloseDelay: TimeSpan.FromMilliseconds(60));
            fixture.AttachWindow(host);

            try
            {
                host.Show(activate: true);
                Dispatcher.UIThread.RunJobs();
                var window = (TestHistoryWindow)host.CurrentWindow!;

                using (fixture.ViewModel.HoldForModalOperation())
                {
                    host.Hide();
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(150, token);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreSame(window, host.CurrentWindow);
                    Assert.IsFalse(window.WasClosed);
                }

                // 模态操作结束后窗口仍处于隐藏状态，重新调度的空闲计时器应将其关闭。
                await Task.Delay(180, token);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(host.CurrentWindow);
                Assert.IsTrue(window.WasClosed);
            }
            finally
            {
                if (host.CurrentWindow is HistoryWindow remaining)
                {
                    remaining.AllowClose = true;
                    remaining.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            return true;
        }, token);
    }

    [TestMethod]
    public async Task HistoryWindowHost_DefersIdleCloseWhileContentDialogIsOpenInHiddenWindow()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(WindowLifecycleHostTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var host = new HistoryWindowHost(
                fixture.ViewModel,
                fixture.Logger.Object,
                null,
                (vm, logger) => new TestHistoryWindow(vm, logger) { Width = 800, Height = 600 },
                idleCloseDelay: TimeSpan.FromMilliseconds(60));
            fixture.AttachWindow(host);

            host.Show(activate: true);
            Dispatcher.UIThread.RunJobs();
            var window = (TestHistoryWindow)host.CurrentWindow!;

            var dialog = new FAContentDialog
            {
                Title = "批量删除确认",
                Content = "确认删除所选记录？",
                CloseButtonText = "取消"
            };
            var dialogTask = dialog.ShowAsync(window);
            Dispatcher.UIThread.RunJobs();

            try
            {
                // 失焦隐藏后祖先窗口不可见（IsEffectivelyVisible 为 false），但对话框本身仍打开，不能销毁窗口。
                host.Hide();
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(dialog.IsEffectivelyVisible);
                Assert.IsTrue(dialog.IsVisible);

                await Task.Delay(150, token);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(window, host.CurrentWindow);
                Assert.IsFalse(window.WasClosed);

                dialog.Hide();
                await dialogTask;
                Dispatcher.UIThread.RunJobs();

                await Task.Delay(180, token);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(host.CurrentWindow);
                Assert.IsTrue(window.WasClosed);
            }
            finally
            {
                if (!window.WasClosed)
                {
                    dialog.Hide();
                    Dispatcher.UIThread.RunJobs();
                    window.AllowClose = true;
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            return true;
        }, token);
    }

    [TestMethod]
    public async Task HistoryWindowHost_FollowsIdleCloseSecondsConfig_DisableAndDynamicUpdates()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(WindowLifecycleHostTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            fixture.Config.SetConfig(new PerformanceConfig { HistoryWindowIdleCloseSeconds = 0 });
            var host = new HistoryWindowHost(
                fixture.ViewModel,
                fixture.Logger.Object,
                fixture.Config,
                (vm, logger) => new TestHistoryWindow(vm, logger) { Width = 800, Height = 600 },
                idleCloseDelay: TimeSpan.FromMilliseconds(60));
            fixture.AttachWindow(host);

            try
            {
                host.Show(activate: true);
                Dispatcher.UIThread.RunJobs();
                var window = (TestHistoryWindow)host.CurrentWindow!;

                // 设为 0 时隐藏窗口不会触发自动销毁。
                host.Hide();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(150, token);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(window, host.CurrentWindow);
                Assert.IsFalse(window.WasClosed);

                // 隐藏期间从 0 改为正数，然后立即改回 0，应取消待销毁计时器。
                fixture.Config.SetConfig(new PerformanceConfig { HistoryWindowIdleCloseSeconds = 120 });
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20, token);
                fixture.Config.SetConfig(new PerformanceConfig { HistoryWindowIdleCloseSeconds = 0 });
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(150, token);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(window, host.CurrentWindow);
                Assert.IsFalse(window.WasClosed);

                // 隐藏期间再次从 0 改为正数，应调度并销毁窗口。
                fixture.Config.SetConfig(new PerformanceConfig { HistoryWindowIdleCloseSeconds = 60 });
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(180, token);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(host.CurrentWindow);
                Assert.IsTrue(window.WasClosed);
            }
            finally
            {
                if (host.CurrentWindow is HistoryWindow remaining)
                {
                    remaining.AllowClose = true;
                    remaining.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            return true;
        }, token);
    }

    [TestMethod]
    public async Task HistoryWindowHost_RestoresScrollOffsetAfterIdleClose_WhenScrollToTopOnReopenIsFalse()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(WindowLifecycleHostTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            fixture.ViewModel.ScrollToTopOnReopen = false;
            var created = new List<TestHistoryWindow>();
            var host = new HistoryWindowHost(
                fixture.ViewModel,
                fixture.Logger.Object,
                null,
                (vm, logger) =>
                {
                    var window = new TestHistoryWindow(vm, logger) { Width = 800, Height = 400 };
                    created.Add(window);
                    return window;
                },
                idleCloseDelay: TimeSpan.FromMilliseconds(60));
            fixture.AttachWindow(host);

            try
            {
                host.Show(activate: true);
                Dispatcher.UIThread.RunJobs();
                var first = created[0];
                first.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var listBox = first.FindControl<ListBox>("_ListBox")!;
                var firstScroll = (ScrollViewer)listBox.Scroll!;
                var maxOffset = Math.Max(0, firstScroll.Extent.Height - firstScroll.Viewport.Height);
                Assert.IsGreaterThan(10, maxOffset, "History list should be scrollable for offset restoration test.");

                var targetOffset = Math.Min(120, maxOffset);
                Assert.IsTrue(first.RestoreScrollOffset(targetOffset));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(host.GetScrollViewMetrics(out var savedOffset, out _, out _));
                Assert.AreEqual(targetOffset, savedOffset, 0.5);

                // 隐藏并等待空闲销毁，重建后应恢复先前保存的滚动位置。
                host.Hide();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(180, token);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(host.CurrentWindow);
                Assert.IsTrue(first.WasClosed);

                host.Show(activate: true);
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(2, created);
                var second = created[1];
                second.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(host.GetScrollViewMetrics(out var restoredOffset, out _, out _));
                Assert.AreEqual(targetOffset, restoredOffset, 0.5);
            }
            finally
            {
                if (host.CurrentWindow is HistoryWindow remaining)
                {
                    remaining.AllowClose = true;
                    remaining.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            return true;
        }, token);
    }

    [TestMethod]
    public async Task HistoryWindow_CloseUnsubscribesPreviewPanelFromTransfersPropertyChanged()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(WindowLifecycleHostTests));
        await session.Dispatch(() =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new TestHistoryWindow(fixture.ViewModel, fixture.Logger.Object) { Width = 800, Height = 600 };
            var panel = window.FindControl<PreviewPanel>("_PreviewPanel")!;
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.AreSame(fixture.ViewModel, panel.ViewModel);
            Assert.IsGreaterThanOrEqualTo(1, CountTargetSubscribers(fixture.ViewModel.Transfers, panel));

            window.AllowClose = true;
            window.Close();
            Dispatcher.UIThread.RunJobs();

            Assert.IsNull(panel.GetValue(PreviewPanel.ViewModelProperty));
            Assert.IsNull(panel.GetValue(PreviewPanel.SelectedItemProperty));
            Assert.IsNull(window.DataContext);
            Assert.AreEqual(0, CountTargetSubscribers(fixture.ViewModel.Transfers, panel));
        }, token);
    }

    private static int CountTargetSubscribers(object source, object target)
    {
        for (var type = source.GetType(); type is not null; type = type.BaseType)
        {
            var field = type.GetField("PropertyChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field?.GetValue(source) is not Delegate multicast)
            {
                continue;
            }

            return multicast.GetInvocationList().Count(handler => ReferenceEquals(handler.Target, target));
        }

        return 0;
    }

    private sealed class TestHistoryWindow(HistoryViewModel model, ILogger logger) : HistoryWindow(model, logger)
    {
        public bool WasClosed { get; private set; }

        protected override void OnClosed(EventArgs e)
        {
            WasClosed = true;
            base.OnClosed(e);
        }
    }
}

[TestClass]
[DoNotParallelize]
public class MainWindowHostTests
{
    public TestContext TestContext { get; set; } = null!;

    private static ConfigurationTestServices? s_migrationServices;
    private static DirectoryInfo? s_tempDirectory;

    public static AppBuilder BuildAvaloniaApp()
    {
        s_migrationServices ??= new ConfigurationTestServices();
        s_tempDirectory ??= Directory.CreateTempSubdirectory("SyncClipboard-mainwindow-host-");
        var services = DesktopAppServicesFactory.Create(s_tempDirectory.FullName, s_migrationServices);
        return AppBuilder.Configure(() => new TestDesktopApp(services))
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup()
    {
        s_migrationServices?.Dispose();
        s_migrationServices = null;
        if (s_tempDirectory?.Exists == true)
        {
            s_tempDirectory.Delete(true);
        }
        s_tempDirectory = null;
    }

    [TestMethod]
    public async Task MainWindowHost_ResourceHostWorksLazily_AndWindowRecreatesOnClose()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MainWindowHostTests));
        await session.Dispatch(async () =>
        {
            var created = new List<ClosableMainWindow>();
            var host = new MainWindowHost(() =>
            {
                var window = new ClosableMainWindow();
                created.Add(window);
                return window;
            });

            try
            {
                // 不提前创建主窗口；剪贴板与存储服务通过轻量资源宿主工作。
                Assert.IsEmpty(created);
                Assert.IsNull(host.CurrentWindow);
                var clipboard = host.Clipboard;
                var storage = host.StorageProvider;
                Assert.IsNotNull(clipboard);
                Assert.IsNotNull(storage);
                Assert.IsEmpty(created);
                Assert.IsNull(host.CurrentWindow);

                await clipboard.SetTextAsync("host-test");
                Assert.AreEqual("host-test", await clipboard.TryGetTextAsync());
                await clipboard.ClearAsync();
                Assert.IsEmpty(created);

                // Show 时创建窗口，关闭后清空 CurrentWindow，再次 Show 时重建。
                host.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(1, created);
                var first = created[0];
                Assert.AreSame(first, host.CurrentWindow);
                Assert.IsTrue(first.IsVisible);
                var firstFrame = first.FindControl<MainView>("_MainView")!.FindControl<FAFrame>("SettingContentFrame")!;
                Assert.IsInstanceOfType<SyncSettingPage>(firstFrame.Content);

                first.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(host.CurrentWindow);
                Assert.IsNull(first.DataContext);

                host.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(2, created);
                var second = created[1];
                Assert.AreNotSame(first, second);
                Assert.AreSame(second, host.CurrentWindow);
            }
            finally
            {
                host.CurrentWindow?.Close();
                Dispatcher.UIThread.RunJobs();
            }

            Assert.IsNull(host.CurrentWindow);
            return true;
        }, token);
    }

    [TestMethod]
    public async Task MainWindow_CancelsCloseWhileContentDialogIsOpen()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MainWindowHostTests));
        await session.Dispatch(async () =>
        {
            var window = new ClosableMainWindow();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var dialog = new FAContentDialog
            {
                Title = "测试对话框",
                Content = "模态提示",
                CloseButtonText = "关闭"
            };
            var dialogTask = dialog.ShowAsync(window);
            Dispatcher.UIThread.RunJobs();

            try
            {
                // 对话框打开时阻止销毁主窗口，避免挂起外部异步会话。
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(window.WasClosed);
                Assert.IsTrue(window.IsVisible);

                dialog.Hide();
                await dialogTask;
                Dispatcher.UIThread.RunJobs();

                window.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(window.WasClosed);
            }
            finally
            {
                if (!window.WasClosed)
                {
                    dialog.Hide();
                    Dispatcher.UIThread.RunJobs();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            return true;
        }, token);
    }

    [TestMethod]
    public async Task MainView_ConfigListenerUnsubscribesOnDetach_WithoutDuplicateDiagnosePage()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MainWindowHostTests));
        await session.Dispatch(() =>
        {
            var config = DesktopApp.Current.Services.GetRequiredService<ConfigManager>();
            var viewModel = DesktopApp.Current.Services.GetRequiredService<MainViewModel>();
            config.SetConfig(new ProgramConfig { DiagnoseMode = false });
            Assert.AreEqual(0, viewModel.MainWindowPage.Count(p => p == PageDefinition.Diagnose));

            var first = new ClosableMainWindow();
            first.Show();
            Dispatcher.UIThread.RunJobs();
            var mainView = first.FindControl<MainView>("_MainView")!;
            Assert.AreEqual(1, CountTargetSubscribers(config, mainView, "ConfigChanged"));

            config.SetConfig(new ProgramConfig { DiagnoseMode = true });
            Assert.AreEqual(1, viewModel.MainWindowPage.Count(p => p == PageDefinition.Diagnose));

            first.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(0, CountTargetSubscribers(config, mainView, "ConfigChanged"));

            config.SetConfig(new ProgramConfig { DiagnoseMode = false });
            Assert.AreEqual(1, viewModel.MainWindowPage.Count(p => p == PageDefinition.Diagnose));

            var second = new ClosableMainWindow();
            second.Show();
            Dispatcher.UIThread.RunJobs();
            var secondView = second.FindControl<MainView>("_MainView")!;
            Assert.AreEqual(1, CountTargetSubscribers(config, secondView, "ConfigChanged"));
            Assert.AreEqual(0, viewModel.MainWindowPage.Count(p => p == PageDefinition.Diagnose));

            config.SetConfig(new ProgramConfig { DiagnoseMode = true });
            Assert.AreEqual(1, viewModel.MainWindowPage.Count(p => p == PageDefinition.Diagnose));

            second.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(0, CountTargetSubscribers(config, secondView, "ConfigChanged"));
            config.SetConfig(new ProgramConfig { DiagnoseMode = false });
        }, token);
    }

    [TestMethod]
    public async Task MainWindow_CleanupBeforeClose_FiresNavigatedFromEventOnActivePage()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MainWindowHostTests));
        await session.Dispatch(() =>
        {
            var window = new ClosableMainWindow();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var mainView = window.FindControl<MainView>("_MainView")!;
            var frame = mainView.FindControl<FAFrame>("SettingContentFrame")!;
            var navigatedFromCount = 0;

            frame.Navigate(typeof(TestNavigablePage));
            Dispatcher.UIThread.RunJobs();
            var page = (TestNavigablePage)frame.Content!;
            page.AddHandler(FAFrame.NavigatedFromEvent, (_, _) => navigatedFromCount++, RoutingStrategies.Direct);

            window.Close();
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual(1, navigatedFromCount);
            Assert.IsNull(frame.Content);
            Assert.IsEmpty(frame.BackStack);
        }, token);
    }

    private static int CountTargetSubscribers(object source, object target, string eventFieldName)
    {
        for (var type = source.GetType(); type is not null; type = type.BaseType)
        {
            var field = type.GetField(eventFieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field?.GetValue(source) is not Delegate multicast)
            {
                continue;
            }

            return multicast.GetInvocationList().Count(handler => ReferenceEquals(handler.Target, target));
        }

        return 0;
    }

    private sealed class TestDesktopApp(ServiceCollection services) : DesktopApp(services)
    {
        public override void Initialize()
        {
            Styles.Add(new FluentAvaloniaTheme());
        }

        public override void OnFrameworkInitializationCompleted()
        {
        }
    }

    private sealed class ClosableMainWindow : MainWindow
    {
        public bool WasClosed { get; private set; }

        protected override bool HideOnClose => false;

        protected override void OnClosed(EventArgs e)
        {
            WasClosed = true;
            base.OnClosed(e);
        }
    }

    private sealed class TestNavigablePage : UserControl;

    private static class DesktopAppServicesFactory
    {
        public static ServiceCollection Create(string directory, ConfigurationTestServices migrationServices)
        {
            var services = AppServices.ConfigureServices();
            var config = (ConfigManager)Activator.CreateInstance(
                typeof(ConfigManager),
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                [Path.Combine(directory, "config.json"), migrationServices.Upgrader],
                null)!;
            var runtimeConfig = new ConfigBase(Path.Combine(directory, "runtime.json"));
            services.AddSingleton(config);
            services.AddKeyedSingleton(SyncClipboard.Core.Commons.Env.RuntimeConfigName, runtimeConfig);
            services.AddSingleton(new Mock<ILogger>().Object);
            services.AddSingleton<IWifiNetworkInfoProvider>(new Mock<IWifiNetworkInfoProvider>().Object);
            services.AddSingleton<IMainWindow>(_ => new MainWindowHost(static () => new ClosableMainWindow()));
            return services;
        }
    }
}
