using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Moq;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.WinUI3.App;
using SyncClipboard.WinUI3.Controls;
using SyncClipboard.WinUI3.Views;
using Windows.Graphics;
using Windows.System;
using User32 = Vanara.PInvoke.User32;

namespace SyncClipboard.Test.WinUI3.History;

[TestClass]
[DoNotParallelize]
public class HistoryGalleryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task GalleryBindsTransferActionsAndDisplaysCurrentMetadata()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunGalleryAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task GalleryOutlineFollowsArrowKeysAcrossRowsWithoutResizingTheThumbnail()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunGallerySelectionAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task SidebarKeepsIconsAndInitialsOnTheSameAxisWhenExpandingAndCollapsing()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunSidebarAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task GearOpensSettingsInPlaceAndSelectingACategoryRestoresTheList()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunSettingsAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task ScaleMenuResizesTitleBarAndRowsWithoutChangingListMode()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunScaleAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task ZoomShortcutsWorkWithImeKeysAndRespectCustomBindings()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunZoomShortcutsAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task HistoryUsesSolidCanvasAndSurfacesInBothThemes()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
            Assert.Inconclusive("High contrast uses system colors.");

        await UITestProcess.RunAsync(RunThemesAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task ListModeMenuControlsSummaryLinesWithAndWithoutPreview()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunListModeAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task FileRowsKeepTheExtensionWithoutRewritingTheTitle()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunFileRowAsync, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task SelectedRowOnlyShowsControlsWhileHovered()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunRowAsync, TestContext.CancellationTokenSource.Token);
    }

    private static async Task<Grid> ShowHistoryAsync(HistoryViewModel model)
    {
        // Attach before constructing the window to keep the browser on in-memory rows.
        model.Attach(Mock.Of<IHistoryWindow>());
        var services = AppCore.Current.Services;
        Application.Current.Resources["IconToggleButtonStyle"] = new Style(typeof(ToggleButton));

        var window = (HistoryWindow)services.GetRequiredService<IHistoryWindow>();
        window.AppWindow.Move(new PointInt32(-32000, -32000));
        // Window-level x:Bind subscriptions start on Activated, even when testing offscreen.
        window.Activate();
        var root = (Grid)((FrameworkElement)window.Content).FindName("_HistoryWindowGrid");
        var list = (ListView)root.FindName("_ListView");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!list.IsLoaded || model.Browser.IsReloading)
            await Task.Delay(10, timeout.Token);
        return root;
    }

    private static async Task RunThemesAsync()
    {
        using var fixture = new HistoryControlsFixture();
        fixture.ViewModel.ShowPreviewPanel = true;
        var root = await ShowHistoryAsync(fixture.ViewModel);
        var list = (ListView)root.FindName("_ListView");
        var preview = (PreviewPanel)root.FindName("_PreviewPanel");
        var row = await AddSelectedItemAsync(root, new HistoryRecordVM(new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = new string('E', 64),
            Text = new string('A', 240),
            Timestamp = DateTime.UtcNow
        }));
        row.ShowActions(true);
        var hover = Descendants<Border>(row).Single(border => border.Name == "HoverActions");
        var actions = Descendants<RecordControlBar>(hover).Single();
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            root.RequestedTheme = theme;
            await Task.Yield();
            root.UpdateLayout();
            var light = theme == ElementTheme.Light;
            AssertSolid(root.Background, light ? (byte)0xF3 : (byte)0x1C);
            var surface = light ? (byte)0xFF : (byte)0x29;
            AssertSolid(list.Background, surface);
            AssertSolid(((Border)preview.Content).Background, surface);
            var background = (LinearGradientBrush)hover.Background;
            var actionOpacity = background.Opacity * background.GradientStops.Last().Color.A / byte.MaxValue;
            Assert.AreEqual(0.85, actionOpacity, 0.005);
            Assert.IsGreaterThanOrEqualTo(background.EndPoint.X, actions.TransformToVisual(hover).TransformPoint(default).X);
        }

        static void AssertSolid(Brush brush, byte shade)
        {
            Assert.IsInstanceOfType<SolidColorBrush>(brush);
            Assert.AreEqual(1d, brush.Opacity);
            Assert.AreEqual(Windows.UI.Color.FromArgb(255, shade, shade, shade), ((SolidColorBrush)brush).Color);
        }
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task WindowDragRegionsLeaveHistoryControlsInteractive()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunDragRegionsAsync, TestContext.CancellationTokenSource.Token);
    }

    private static async Task RunDragRegionsAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        model.Filters.TagOptions.Add(new HistoryTagFilter(null, 1, false, _ => { }));
        model.Filters.TagOptions.Add(new HistoryTagFilter("Sample", 1, false, _ => { }));
        var root = await ShowHistoryAsync(model);
        var window = (HistoryWindow)AppCore.Current.Services.GetRequiredService<IHistoryWindow>();
        var source = InputNonClientPointerSource.GetForWindowId(window.AppWindow.Id);
        var categories = (ListView)root.FindName("_Categories");
        var tags = (ItemsControl)root.FindName("_TagFilterItems");
        var scroll = (ScrollViewer)root.FindName("_TagFilterScroll");
        foreach (var compact in new[] { false, true })
        {
            model.ShowPreviewPanel = compact;
            model.UiScalePercent = compact ? 80 : 100;
            root.UpdateLayout();
            Assert.IsTrue(Draggable(categories, categories.ActualHeight - 8), "Below the last category");
            Assert.IsTrue(Draggable((Grid)root.FindName("_TagBar")), "After the last tag");
            Assert.IsFalse(Draggable((ListViewItem)categories.ContainerFromIndex(0)));
            foreach (var name in new[] { "_SearchTextBox", "_ButtonArea", "_Transfers", "_ManageCategories", "_TagActions", "_ListView" })
                Assert.IsFalse(Draggable((FrameworkElement)root.FindName(name)), name);
            Assert.AreEqual(2, CheckVisibleTags());
        }

        for (var i = 0; i < 40; i++)
            model.Filters.TagOptions.Add(new HistoryTagFilter($"Long sample tag {i}", 1, false, _ => { }));
        root.UpdateLayout();
        window.ToggleTagBarExpanded();
        root.UpdateLayout();
        Assert.IsGreaterThan(0d, scroll.ScrollableHeight);
        Assert.IsGreaterThan(2, CheckVisibleTags());
        scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (scroll.VerticalOffset == 0)
            await Task.Delay(10, timeout.Token);
        root.UpdateLayout();
        Assert.IsGreaterThan(0, CheckVisibleTags());

        model.Filters.ShowTagBar = false;
        root.UpdateLayout();
        Assert.IsFalse(Draggable((ListView)root.FindName("_ListView"), 8), "List after hiding the tag bar");

        int CheckVisibleTags()
        {
            var count = 0;
            foreach (var tag in Descendants<HistoryFilterButton>(tags))
            {
                var y = tag.TransformToVisual(scroll).TransformPoint(default).Y + tag.ActualHeight / 2;
                if (y < 0 || y >= scroll.ActualHeight)
                    continue;
                Assert.IsFalse(Draggable(tag), tag.Content.ToString());
                count++;
            }
            return count;
        }

        bool Draggable(FrameworkElement element, double? y = null)
        {
            var center = new Windows.Foundation.Point(element.ActualWidth / 2, y ?? element.ActualHeight / 2);
            var point = element.TransformToVisual(root.XamlRoot.Content).TransformPoint(center);
            var xPixel = point.X * root.XamlRoot.RasterizationScale;
            var yPixel = point.Y * root.XamlRoot.RasterizationScale;
            bool Contains(RectInt32 r) => xPixel >= r.X && xPixel < r.X + r.Width && yPixel >= r.Y && yPixel < r.Y + r.Height;
            return source.GetRegionRects(NonClientRegionKind.Caption).Any(Contains)
                && !source.GetRegionRects(NonClientRegionKind.Passthrough).Any(Contains);
        }
    }

    private static async Task RunSidebarAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        var editor = model.Filters.CreateCategoryEditor();
        editor.Name = "Sample";
        Assert.IsTrue(editor.TrySave(), editor.Error);
        var root = await ShowHistoryAsync(model);
        var sidebar = (Grid)root.FindName("_Sidebar");
        var categories = (ListView)root.FindName("_Categories");
        double? compactCenter = null;
        foreach (var compact in new[] { true, false, true })
        {
            model.ShowPreviewPanel = compact;
            root.UpdateLayout();
            compactCenter ??= sidebar.ActualWidth / 2;
            Assert.AreEqual(compact, sidebar.ActualWidth / 2 == compactCenter);
            var items = categories.Items.Cast<object>().Select(item => (FrameworkElement)categories.ContainerFromItem(item))
                .Append((Button)root.FindName("_Transfers")).Append((Button)root.FindName("_ManageCategories"));
            foreach (var item in items)
            {
                var icon = Descendants<FrameworkElement>(item).Single(child => (child is FontIcon or Viewbox) && IsVisible(child));
                var center = icon.TransformToVisual(sidebar).TransformPoint(new Windows.Foundation.Point(icon.ActualWidth / 2, 0));
                Assert.AreEqual(compactCenter.Value, center.X, 0.5, $"Off-center icon in {item.Name} {item.DataContext}, compact={compact}.");
            }
        }
    }

    private static async Task RunSettingsAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var root = await ShowHistoryAsync(fixture.ViewModel);
        var gear = (Button)root.FindName("_ManageCategories");
        var categories = (ListView)root.FindName("_Categories");
        var content = (FrameworkElement)root.FindName("_MainContentGrid");
        var settings = (FrameworkElement)root.FindName("_HistorySettings");
        Assert.IsTrue(IsVisible(content));
        Assert.IsFalse(IsVisible(settings));

        new ButtonAutomationPeer(gear).Invoke();
        await Task.Yield();
        root.UpdateLayout();
        Assert.IsTrue(IsVisible(categories));
        Assert.IsTrue(IsVisible(gear));
        Assert.AreEqual(-1, categories.SelectedIndex);
        Assert.IsFalse(IsVisible(content));
        Assert.IsTrue(IsVisible(settings));

        var tabs = (SelectorBar)root.FindName("_SettingsTabs");
        tabs.SelectedItem = (SelectorBarItem)root.FindName("_ShortcutTab");
        root.UpdateLayout();
        var shortcuts = (HistoryShortcutSettingsView)root.FindName("_ShortcutsView");
        Assert.IsTrue(IsVisible(shortcuts));
        Assert.AreEqual(Enum.GetValues<HistoryShortcutAction>().Length, ((ItemsControl)shortcuts.FindName("_Rows")).Items.Count);

        categories.SelectedIndex = 0;
        root.UpdateLayout();
        Assert.IsTrue(IsVisible(content));
        Assert.IsFalse(IsVisible(settings));
    }

    private static async Task<HistoryListViewItem> AddSelectedItemAsync(FrameworkElement root, HistoryRecordVM record)
    {
        var list = (ListView)root.FindName("_ListView");
        AppCore.Current.Services.GetRequiredService<HistoryRows>().Mutable.Add(record);
        root.UpdateLayout();
        Assert.AreEqual(1, list.Items.Count);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (list.ContainerFromIndex(0) is not ListViewItem { IsLoaded: true })
            await Task.Delay(10, timeout.Token);
        list.SelectedIndex = 0;
        list.UpdateLayout();
        return (HistoryListViewItem)list.ContainerFromIndex(0);
    }

    private static RadioMenuFlyoutItem[] MenuOptions(FrameworkElement root, string title)
    {
        var flyout = (MenuFlyout)((Button)root.FindName("_MenuButton")).Flyout;
        var menu = flyout.Items.OfType<MenuFlyoutSubItem>().Single(item => item.Text == title);
        return menu.Items.OfType<RadioMenuFlyoutItem>().ToArray();
    }

    private static async Task RunZoomShortcutsAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        var root = await ShowHistoryAsync(model);
        var window = (HistoryWindow)AppCore.Current.Services.GetRequiredService<IHistoryWindow>();
        model.Attach(window);
        window.FocusSearch();
        var scales = MenuOptions(root, Strings.HistoryUiScale);
        var ctrl = new Hotkey(Key.Ctrl);
        const VirtualKey plus = (VirtualKey)User32.VK.VK_OEM_PLUS;
        const VirtualKey minus = (VirtualKey)User32.VK.VK_OEM_MINUS;
        const VirtualKey ime = (VirtualKey)User32.VK.VK_PROCESSKEY;
        var minusScan = User32.MapVirtualKey((uint)minus, User32.MAPVK.MAPVK_VK_TO_VSC);

        window.HandleHistoryKeyDown(VirtualKey.Control, VirtualKey.Control, 0, ctrl, false);
        Assert.IsTrue(window.HandleHistoryKeyDown(ime, plus, 0, ctrl, false));
        Assert.AreEqual("110%", scales.Single(option => option.IsChecked).Text);
        Assert.IsTrue(window.HandleHistoryKeyDown(VirtualKey.None, VirtualKey.None, minusScan, ctrl, false));
        Assert.AreEqual("100%", scales.Single(option => option.IsChecked).Text);
        Assert.IsFalse(window.HandleHistoryKeyDown(ime, plus, 0, Hotkey.Nothing, false));

        model.OnPopupOpened();
        Assert.IsTrue(window.HandleHistoryKeyDown(plus, plus, 0, ctrl, false));
        Assert.AreEqual(110, model.UiScalePercent);
        Assert.IsFalse(window.HandleHistoryKeyDown(VirtualKey.P, VirtualKey.P, 0, ctrl, false));
        using (model.HoldForModalOperation())
        {
            Assert.IsFalse(window.HandleHistoryKeyDown(minus, minus, 0, ctrl, false));
        }

        AppCore.Current.Services.GetRequiredService<ConfigManager>().SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = { [HistoryShortcutAction.ZoomIn] = new Hotkey(Key.F4) }
        });
        Assert.IsFalse(window.HandleHistoryKeyDown(ime, plus, 0, ctrl, false));
        Assert.AreEqual(110, model.UiScalePercent);
    }

    private static async Task RunScaleAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        model.Width = 1100;
        model.Height = 660;
        var root = await ShowHistoryAsync(model);
        var titleBar = (FrameworkElement)root.FindName("_TitleBar");
        var row = await AddSelectedItemAsync(root, new HistoryRecordVM(new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = new string('D', 64),
            Text = "Sample",
            Timestamp = DateTime.UtcNow
        }));
        var scales = MenuOptions(root, Strings.HistoryUiScale);
        var modes = MenuOptions(root, Strings.HistoryListMode);
        var mode = modes.Single(item => item.IsChecked);
        Assert.AreEqual(11, scales.Length);
        Assert.AreEqual("100%", scales.Single(item => item.IsChecked).Text);

        // Measure in window coordinates so the ancestor's scale is included.
        double DisplayHeight(FrameworkElement element) => element.TransformToVisual(root.XamlRoot.Content)
            .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight)).Height;

        var titleHeight = DisplayHeight(titleBar);
        var rowHeight = DisplayHeight(row);
        Assert.IsGreaterThan(0, titleHeight);
        Assert.IsGreaterThan(0, rowHeight);
        foreach (var percent in new[] { 50, 200, 100 })
        {
            var option = scales.Single(item => item.Text == $"{percent}%");
            new MenuFlyoutItemAutomationPeer(option).Invoke();
            await Task.Yield();
            root.UpdateLayout();
            Assert.AreSame(option, scales.Single(item => item.IsChecked));
            Assert.AreSame(mode, modes.Single(item => item.IsChecked));
            Assert.AreEqual(titleHeight * percent / 100, DisplayHeight(titleBar), 1);
            Assert.AreEqual(rowHeight * percent / 100, DisplayHeight(row), 1);
        }
    }

    private static async Task RunListModeAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        var root = await ShowHistoryAsync(model);
        var row = await AddSelectedItemAsync(root, new HistoryRecordVM(new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = new string('C', 64),
            Text = "First\r\nSecond",
            Timestamp = DateTime.UtcNow
        }));
        var options = MenuOptions(root, Strings.HistoryListMode);
        var summary = Descendants<TextBlock>(row).Single(label => label.Text.Contains("First"));
        Assert.AreEqual(Strings.HistoryListSingleLineWhenPreview, options.Single(item => item.IsChecked).Text);
        foreach (var (mode, text) in model.ListModeOptions)
        {
            var option = options.Single(item => item.Text == text);
            new MenuFlyoutItemAutomationPeer(option).Invoke();
            await Task.Yield();
            Assert.AreEqual(mode, model.ListMode);
            Assert.AreSame(option, options.Single(item => item.IsChecked));
            foreach (var preview in new[] { true, false })
            {
                model.ShowPreviewPanel = preview;
                root.UpdateLayout();
                var multiple = mode == HistoryListMode.MultiLine || (mode == HistoryListMode.SingleLineWhenPreview && !preview);
                Assert.AreEqual(multiple, summary.Text.Contains("Second"));
            }
        }
    }

    private static async Task RunFileRowAsync()
    {
        using var fixture = new HistoryControlsFixture();
        fixture.ViewModel.ListMode = HistoryListMode.MultiLine;
        var root = await ShowHistoryAsync(fixture.ViewModel);
        var name = "project-" + new string('w', 240) + "-2025.pdf";
        var record = new HistoryRecordVM(new HistoryRecord
        {
            Type = ProfileType.File,
            Hash = new string('F', 64),
            Text = name,
            Title = "title-" + name,
            Timestamp = DateTime.UtcNow
        });
        var row = await AddSelectedItemAsync(root, record);
        var labels = Descendants<TextBlock>(row).Select(label => label.Text).ToArray();
        var file = labels.Single(text => text.StartsWith("project-", StringComparison.Ordinal));
        Assert.Contains("...", file);
        Assert.EndsWith(".pdf", file);
        Assert.Contains(record.Title!, labels);
        Assert.AreEqual(name, record.Text);
    }

    private static async Task RunRowAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var root = await ShowHistoryAsync(fixture.ViewModel);
        var text = new string('A', 240);
        var row = await AddSelectedItemAsync(root, new HistoryRecordVM(new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = new string('B', 64),
            Text = text,
            Timestamp = DateTime.UtcNow
        }));
        var actions = Descendants<RecordControlBar>(row).Single();
        var summary = Descendants<TextBlock>(row).Single(label => label.Text == text);
        var contentWidth = summary.ActualWidth;
        var rowHeight = row.ActualHeight;
        Assert.IsTrue(row.IsSelected);
        Assert.IsFalse(IsVisible(actions));
        row.ShowActions(true);
        root.UpdateLayout();
        Assert.IsTrue(IsVisible(actions));
        Assert.AreEqual(contentWidth, summary.ActualWidth);
        Assert.AreEqual(rowHeight, row.ActualHeight);
        Assert.IsLessThan(contentWidth, actions.TransformToVisual(summary).TransformPoint(default).X);
        row.ShowActions(false);
        Assert.IsTrue(row.IsSelected);
        Assert.IsFalse(IsVisible(actions));
    }

    private static async Task RunGallerySelectionAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        model.Height = 660;
        model.Filters.SelectedFilter = HistoryFilterType.Image;
        var root = await ShowHistoryAsync(model);
        var window = AppCore.Current.Services.GetRequiredService<IHistoryWindow>();
        model.Attach(window);
        var list = (ListView)root.FindName("_ListView");
        var rows = AppCore.Current.Services.GetRequiredService<HistoryRows>().Mutable;
        foreach (var id in "0123456789AB")
        {
            var record = new HistoryRecord { Type = ProfileType.Image, Hash = new string(id, 64), Text = $"{id}.png" };
            rows.Add(new HistoryRecordVM(record));
        }

        root.UpdateLayout();
        await Task.Yield();
        var columns = window.GalleryColumnCount;
        Assert.IsGreaterThan(1, columns);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (list.ContainerFromIndex(columns + 1) is not ListViewItem { IsLoaded: true })
            await Task.Delay(10, timeout.Token);
        model.Selection.SelectedItem = rows[0];
        root.UpdateLayout();
        var first = (HistoryListViewItem)list.ContainerFromIndex(0);
        var below = (HistoryListViewItem)list.ContainerFromIndex(columns);
        var offset = below.TransformToVisual(first).TransformPoint(default);
        Assert.AreEqual(0d, offset.X, 0.5);
        Assert.AreEqual(first.ActualHeight, offset.Y, 0.5);
        var thumbnail = Descendants<Image>(first).Single();
        var size = thumbnail.ActualSize;
        first.ShowActions(true);
        var moves = new[] { (Key.Down, columns), (Key.Right, columns + 1), (Key.Up, 1), (Key.Left, 0) };
        foreach (var (key, index) in moves)
        {
            Assert.IsTrue(model.HandleKeyPress(key));
            await Task.Yield();
            root.UpdateLayout();
            var outlined = Descendants<HistoryListViewItem>(list).Single(HasOutline);
            Assert.AreSame(rows[index], outlined.Content);
            Assert.AreEqual(size, thumbnail.ActualSize);
        }

        static bool HasOutline(HistoryListViewItem tile) => Descendants<Border>(tile).Any(border =>
            IsVisible(border) && border.BorderBrush is not null && border.BorderThickness.Equals(new Thickness(2)) &&
            border.ActualSize == tile.ActualSize);
    }

    private static async Task RunGalleryAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        model.Filters.SelectedFilter = HistoryFilterType.Image;
        model.Transfers.EnableSyncHistory = true;
        var root = await ShowHistoryAsync(model);
        var record = new HistoryRecordVM(new HistoryRecord
        {
            Type = ProfileType.Image,
            Hash = new string('A', 64),
            Title = "Image",
            Text = "clip.png",
            Size = 1024,
            Timestamp = DateTime.UtcNow
        });
        Assert.IsTrue(model.ShowImageGallery);
        var tile = await AddSelectedItemAsync(root, record);
        Button Action(string name) => Descendants<Button>(tile).Single(button => AutomationProperties.GetName(button) == name);
        var copy = Action(Strings.Copy);
        var star = Action(Strings.HistoryMultiSelectStar);
        var unstar = Action(Strings.HistoryMultiSelectUnstar);
        Assert.IsFalse(IsVisible(copy));
        Assert.IsFalse(IsVisible(star));
        Assert.IsFalse(IsVisible(unstar));
        tile.ShowActions(true);
        Assert.IsTrue(IsVisible(copy));
        Assert.IsTrue(IsVisible(star));
        Assert.IsFalse(IsVisible(unstar));
        tile.ShowActions(false);
        Assert.IsFalse(IsVisible(copy));
        Assert.IsFalse(IsVisible(star));
        record.Stared = true;
        root.UpdateLayout();
        Assert.IsTrue(IsVisible(unstar));
        Assert.IsFalse(IsVisible(copy));
        Assert.AreEqual(new Thickness(0), unstar.BorderThickness);
        tile.ShowActions(true);
        Assert.IsFalse(IsVisible(star));
        Assert.IsTrue(IsVisible(unstar));
        record.Stared = false;
        Assert.IsTrue(IsVisible(star));
        Assert.IsFalse(IsVisible(unstar));
        tile.ShowActions(false);
        Assert.IsFalse(IsVisible(star));
        var labels = Descendants<TextBlock>(tile).ToArray();
        var name = labels.Single(label => label.Text == "Image");
        var size = labels.Single(label => label.Text == "1 KB");
        var time = labels.Single(label => label.Text == record.RelativeTime);
        Assert.IsLessThan(0d, name.TransformToVisual(size).TransformPoint(default).Y);
        Assert.IsLessThan(time.TransformToVisual(tile).TransformPoint(default).X,
            size.TransformToVisual(tile).TransformPoint(default).X);
        record.Title = "";
        record.Size = 2048;
        root.UpdateLayout();
        Assert.AreEqual("clip.png", name.Text);
        Assert.AreEqual("2 KB", size.Text);
        var upload = Descendants<Button>(tile).Single(button => button.Command == model.Transfers.UploadLocalHistoryCommand);
        Assert.AreSame(record, upload.CommandParameter);
        record.IsUploading = true;
        record.UploadProgress = 42;
        root.UpdateLayout();
        var cancel = Descendants<Button>(tile).Single(button => button.Command == model.Transfers.CancelUploadCommand);
        Assert.AreSame(record, cancel.CommandParameter);
        var ring = (ProgressRing)cancel.Content;
        Assert.IsTrue(ring.IsActive);
        Assert.AreEqual(42d, ring.Value);

        model.Transfers.ActiveCount = 12;
        root.UpdateLayout();
        var badge = Descendants<InfoBadge>(root).Single();
        Assert.AreEqual(12, badge.Value);
        Assert.IsTrue(IsVisible(badge));
        Assert.IsGreaterThan(0, badge.ActualWidth);
        model.Transfers.ActiveCount = 0;
        root.UpdateLayout();
        Assert.IsFalse(IsVisible(badge));
    }

    private static bool IsVisible(UIElement element)
    {
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: Visibility.Collapsed })
                return false;
        }
        return true;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }
}
