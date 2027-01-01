using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using SkiaSharp;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Desktop.Controls;
using SyncClipboard.Desktop.Views;
using SyncClipboard.Shared.Profiles;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;
using Hotkey = SyncClipboard.Core.Models.Keyboard.Hotkey;
using ShortcutKey = SyncClipboard.Core.Models.Keyboard.Key;

namespace SyncClipboard.Test.Desktop.History;

[TestClass]
[DoNotParallelize]
public class HistoryBrowserTests
{
    public TestContext TestContext { get; set; } = null!;

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions());

    [TestMethod]
    public async Task ModifiedClicksKeepNativeSelectionInSyncThroughReloadAndExit()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object);
            var list = window.FindControl<ListBox>("_ListBox")!;
            var selection = fixture.ViewModel.Selection;
            void Click(int index, RawInputModifiers modifiers, MouseButton button = MouseButton.Left)
            {
                window.UpdateLayout();
                var row = list.ContainerFromIndex(index)!;
                var point = row.TranslatePoint(new Rect(row.Bounds.Size).Center, window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, button, modifiers);
                window.MouseUp(point, button, modifiers);
                Dispatcher.UIThread.RunJobs();
            }

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                list.SelectedIndex = 0;
                Click(2, RawInputModifiers.Control);
                Assert.IsTrue(selection.IsMultiSelecting);
                Assert.AreEqual(2, list.SelectedItems!.Count);
                Click(4, RawInputModifiers.Shift);
                Assert.AreEqual(4, list.SelectedItems!.Count);
                Click(1, RawInputModifiers.None, MouseButton.Right);
                Assert.AreSame(fixture.Records[4], selection.SelectedItem);
                Assert.AreEqual(4, list.SelectedItems!.Count);
                var previous = fixture.Records[2];
                await fixture.ReloadAsync();
                Dispatcher.UIThread.RunJobs();
                Assert.AreNotSame(previous, fixture.Records[2]);
                Assert.AreEqual(4, list.SelectedItems!.Count);
                ReadOnlySpan<int> selectedIndices = [0, 2, 3, 4];
                foreach (var index in selectedIndices)
                    Assert.IsTrue(list.SelectedItems!.Cast<object>().Any(row => ReferenceEquals(row, fixture.Records[index])));

                selection.ExitMultiSelect();
                Dispatcher.UIThread.RunJobs();
                list.SelectedIndex = 1;
                Assert.AreSame(fixture.Records[1], selection.PreviewedHistoryItem);
                Assert.AreEqual(1, list.SelectedItems!.Count);
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
            return true;
        }, token);
    }

    [TestMethod]
    [DataRow(512, 1)]
    [DataRow(850, 1)]
    [DataRow(512, 4)]
    [DataRow(850, 4)]
    public async Task RowActionsOverlayContentOnHoverWithoutChangingLayout(int width, int lines)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        var record = fixture.Records[1];
        fixture.ViewModel.ListMode = lines == 1 ? HistoryListMode.SingleLine : HistoryListMode.MultiLine;
        record.Text = string.Join(Environment.NewLine, Enumerable.Repeat(new string('A', 240), lines));
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(() =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object) { Width = width };
            try
            {
                window.Show();
                var list = window.FindControl<ListBox>("_ListBox")!;
                list.SelectedIndex = 0;
                window.UpdateLayout();
                var row = list.ContainerFromItem(record)!;
                var time = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == record.RelativeTime);
                var summary = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == record.Text);
                var actions = row.GetVisualDescendants().OfType<RecordControlBar>().Single();
                Assert.IsTrue(time.IsEffectivelyVisible);
                Assert.IsFalse(actions.IsEffectivelyVisible);
                var position = time.TranslatePoint(default, list)!.Value;
                var contentSize = summary.Bounds.Size;
                var rowHeight = row.Bounds.Height;

                list.SelectedItem = record;
                window.UpdateLayout();
                Assert.IsFalse(actions.IsEffectivelyVisible);
                window.MouseMove(row.TranslatePoint(new Rect(row.Bounds.Size).Center, window)!.Value);
                window.UpdateLayout();
                Assert.IsTrue(actions.IsEffectivelyVisible);
                Assert.AreEqual(contentSize, summary.Bounds.Size);
                Assert.AreEqual(rowHeight, row.Bounds.Height);
                var content = summary.FindAncestorOfType<Grid>()!;
                var mask = actions.FindAncestorOfType<Border>()!;
                Assert.IsNotNull(mask.Background);
                Assert.AreEqual(content.Bounds.Height, mask.Bounds.Height);
                var actionCenter = actions.TranslatePoint(new Rect(actions.Bounds.Size).Center, row)!.Value;
                Assert.AreEqual(rowHeight / 2, actionCenter.Y, 1);
                Assert.IsLessThan(contentSize.Width, actions.TranslatePoint(default, summary)!.Value.X);
                Assert.IsLessThan(position.X, actions.TranslatePoint(new Point(actions.Bounds.Width, 0), list)!.Value.X);
                Assert.AreEqual(position, time.TranslatePoint(default, list)!.Value);
                window.MouseMove(default);
                window.UpdateLayout();
                Assert.IsFalse(actions.IsEffectivelyVisible);
                Assert.AreSame(record, list.SelectedItem);

                list.SelectedIndex = 0;
                window.MouseMove(row.TranslatePoint(new Rect(row.Bounds.Size).Center, window)!.Value);
                window.UpdateLayout();
                Assert.IsTrue(actions.IsEffectivelyVisible);
                Assert.AreEqual(position, time.TranslatePoint(default, list)!.Value);
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
        }, token);
    }

    [TestMethod]
    public async Task ScaleShortcutsUpdateTheMenuAndKeepSearchFocused()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object);
            try
            {
                window.Show();
                window.FocusSearch();
                var menu = (FAMenuFlyout)window.FindControl<Button>("_MenuButton")!.Flyout!;
                var scales = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.HistoryUiScale);
                string? SelectedScale() => scales.Items.OfType<FARadioMenuFlyoutItem>().Single(item => item.IsChecked).Text;

                window.KeyTextInput("record");
                window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
                window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "=");
                window.KeyRelease(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "=");
                Assert.AreEqual("110%", SelectedScale());
                window.KeyPress(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                window.KeyRelease(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, "-");
                window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);
                Assert.AreEqual("100%", SelectedScale());
                window.KeyTextInput(" 12");
                Assert.AreEqual("record 12", fixture.ViewModel.Filters.SearchText);
                await fixture.ReloadAsync();
            }
            finally
            {
                window.Close();
                window.Content = null;
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task ClearSearchKeepsCategoryTagsAndTypingFocus()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.AddTagsAsync();
        var model = fixture.ViewModel;
        await model.Filters.RefreshTagOptionsAsync();
        fixture.SetFilterWithoutReload(HistoryFilterType.Text);
        model.Filters.SelectedTags = ["Red"];
        await fixture.ReloadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(model, fixture.Logger.Object);
            try
            {
                window.Show();
                window.FocusSearch();
                var search = window.FindControl<TextBox>("_SearchTextBox")!;
                var clear = window.FindControl<Button>("_ClearSearch")!;
                Assert.IsFalse(clear.IsEffectivelyVisible);
                window.KeyTextInput("record 12");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.AreEqual("record 12", model.Filters.SearchText);
                Assert.IsTrue(clear.IsEffectivelyVisible);
                var point = clear.TranslatePoint(new Rect(clear.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(string.Empty, search.Text);
                Assert.IsFalse(clear.IsEffectivelyVisible);
                Assert.AreEqual(HistoryFilterType.Text, model.Filters.SelectedFilter);
                Assert.AreEqual("Red", model.Filters.SelectedTags.Single());
                window.KeyTextInput("next");
                Assert.AreEqual("next", model.Filters.SearchText);
                await fixture.ReloadAsync();
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task TransfersStaysAboveCategoryManagementWhenSwitchingCustomCategoriesAndResizing()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        var model = fixture.ViewModel;
        await fixture.AddTagsAsync();
        await model.Filters.RefreshTagOptionsAsync();
        var editor = model.Filters.CreateCategoryEditor();
        editor.Name = "Project";
        Assert.IsTrue(editor.TrySave(), editor.Error);
        await fixture.ReloadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(model, fixture.Logger.Object);
            var transfers = window.FindControl<Button>("_Transfers")!;
            var manage = window.FindControl<Button>("_ManageCategories")!;
            try
            {
                window.Show();
                var badge = window.GetVisualDescendants().OfType<FAInfoBadge>().Single();
                for (var i = 0; i < 16; i++)
                {
                    window.Height = i % 4 < 2 ? 622 : 300;
                    model.ShowPreviewPanel = i % 6 < 3;
                    model.Filters.Categories.Selected = i % 2 == 0 ? model.Filters.Categories.Options[0] : model.Filters.Categories.Options[^1];
                    await fixture.ReloadAsync();
                    model.Transfers.ActiveCount = i;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var center = transfers.TranslatePoint(new Rect(transfers.Bounds.Size).Center, window)!.Value;
                    Assert.IsTrue(transfers.IsEffectivelyVisible);
                    Assert.AreEqual(i > 0, badge.IsEffectivelyVisible);
                    Assert.AreEqual(i, badge.Value);
                    var manageTop = manage.TranslatePoint(default, window)!.Value.Y;
                    Assert.IsTrue(manage.IsEffectivelyVisible);
                    Assert.IsTrue(manageTop >= window.Bounds.Height - 48 && manageTop < window.Bounds.Height);
                    var gap = manageTop - (center.Y + (transfers.Bounds.Height / 2));
                    Assert.IsTrue(gap is >= 0 and <= 8, $"Unexpected gap between sidebar buttons: {gap}.");
                    // Hit testing uses the last rendered frame, which can predate the resize.
                    var rendered = false;
                    window.RequestAnimationFrame(_ => rendered = true);
                    for (var frame = 0; frame < 30 && !rendered; frame++)
                    {
                        await Task.Delay(10, token);
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Dispatcher.UIThread.RunJobs();
                    }
                    Assert.IsTrue(rendered);
                    var hit = window.InputHitTest(center) as Visual;
                    Assert.AreSame(transfers, hit?.FindAncestorOfType<Button>(includeSelf: true),
                        $"Step {i} at {center} hit {hit} in {window.Bounds}.");
                }
                ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(transfers)!).Invoke();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(HistoryFilterType.Transferring, model.Filters.SelectedFilter);
                await fixture.ReloadAsync();
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task SidebarKeepsIconsAndInitialsOnTheSameAxisWhenExpandingAndCollapsing()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        var model = fixture.ViewModel;
        var editor = model.Filters.CreateCategoryEditor();
        editor.Name = "Project";
        Assert.IsTrue(editor.TrySave(), editor.Error);
        await fixture.ReloadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(() =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(model, fixture.Logger.Object) { Width = 600, Height = 530 };
            try
            {
                window.Show();
                var sidebar = window.FindControl<Grid>("_Sidebar")!;
                var list = window.FindControl<ListBox>("_Categories")!;
                var transfers = window.FindControl<Button>("_Transfers")!;
                var manage = window.FindControl<Button>("_ManageCategories")!;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var axis = sidebar.Bounds.Width / 2;
                ReadOnlySpan<int> widths = [600, 850, 600];
                foreach (var width in widths)
                {
                    window.Width = width;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var compact = width == 600;
                    var categories = list.GetRealizedContainers().ToArray();
                    Assert.IsTrue(categories.Any(item => item.DataContext is HistoryCategoryOption { IsCustom: true }));
                    Assert.IsTrue(categories.Any(item => item.DataContext is HistoryCategoryOption { IsCustom: false }));
                    foreach (var item in categories.Append(transfers).Append(manage))
                    {
                        var icon = item.GetVisualDescendants().OfType<Control>()
                            .Where(child => child.IsEffectivelyVisible)
                            .Single(child => child is Avalonia.Controls.Shapes.Path or TextBlock { Name: "CategoryInitials" });
                        var x = icon.TranslatePoint(new Rect(icon.Bounds.Size).Center, sidebar)!.Value.X;
                        Assert.AreEqual(axis, x, 0.5, $"Off-center icon in {item.DataContext} at width {width}.");
                        var label = item.GetVisualDescendants().OfType<TextBlock>()
                            .Single(text => text.Classes.Contains("CategoryLabel"));
                        Assert.AreEqual(!compact, label.IsEffectivelyVisible);
                    }
                }
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
        }, token);
    }

    [TestMethod]
    public async Task CategoryDragMovesWithoutSwitchingFilterAndClickStillSelects()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var categories = model.Filters.Categories;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(model, fixture.Logger.Object);
            var list = window.FindControl<ListBox>("_Categories")!;
            Point Center(int index)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var row = list.ContainerFromIndex(index)!;
                return row.TranslatePoint(new Rect(row.Bounds.Size).Center, window)!.Value;
            }
            void Drag(int from, Point to)
            {
                var start = Center(from);
                window.MouseMove(start);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(to);
                window.MouseUp(to, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            try
            {
                window.Show();
                var selected = categories.Selected;
                var image = categories.Options.Single(c => c.Kind == HistoryFilterType.Image);
                Drag(categories.Options.IndexOf(image), Center(0));
                Assert.AreEqual(image, categories.Options[0]);
                Assert.AreEqual(selected, categories.Selected);
                Assert.AreEqual(selected, list.SelectedItem);
                Drag(0, new Point(400, 200));
                Assert.AreEqual(image, categories.Options[0]);
                Drag(0, Center(3));
                Assert.AreEqual(image, categories.Options[3]);
                Drag(3, Center(3));
                Assert.AreEqual(image, categories.Selected);
                Drag(3, Center(1));
                Assert.AreEqual(image, categories.Options[1]);
                Assert.AreEqual(image, list.SelectedItem);
                Assert.AreEqual(1, list.SelectedIndex);
                model.Filters.NavigateToPreviousFilter();
                Assert.AreEqual(categories.Options[0], list.SelectedItem);
                var transfers = window.FindControl<Button>("_Transfers")!;
                ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(transfers)!).Invoke();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(HistoryFilterType.Transferring, model.Filters.SelectedFilter);
                Assert.IsNull(list.SelectedItem);
                model.Filters.NavigateToNextFilter();
                Assert.AreEqual(categories.Options[0], list.SelectedItem);
                model.Filters.NavigateToPreviousFilter();
                Assert.AreEqual(categories.Options[^1], list.SelectedItem);
                model.Filters.NavigateToNextFilter();
                Assert.AreEqual(categories.Options[0], list.SelectedItem);
                await fixture.ReloadAsync();
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task CategoryDragScrollsAtEdgeAndEscapeCancelsWithoutChangingOrder()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var listItems = model.Filters.Categories.Options;
            for (var i = 0; i < 16; i++)
                listItems.Add(new HistoryCategoryOption(HistoryFilterType.Custom, $"Project {i}"));
            var window = new HistoryWindow(model, fixture.Logger.Object) { Height = 330 };
            try
            {
                window.Show();
                window.UpdateLayout();
                var list = window.FindControl<ListBox>("_Categories")!;
                var first = list.ContainerFromIndex(0)!;
                var start = first.TranslatePoint(new Rect(first.Bounds.Size).Center, window)!.Value;
                var edge = list.TranslatePoint(new Point(15, list.Bounds.Height - 5), window)!.Value;
                var scroll = list.FindDescendantOfType<ScrollViewer>()!;
                var before = listItems.ToArray();
                window.MouseMove(start);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(edge);
                for (var i = 0; i < 100 && scroll.Offset.Y <= 0; i++)
                    await Task.Delay(10, token);
                Assert.IsGreaterThan(0, scroll.Offset.Y);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                window.MouseUp(edge, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(before, listItems.ToArray());
                Assert.IsTrue(window.IsVisible);
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task SettingsManageCategoryOrderAndVisibilityWhileSidebarStaysInteractive()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        var model = fixture.ViewModel;
        var editor = model.Filters.CreateCategoryEditor();
        editor.Name = "Bookmarks";
        Assert.IsTrue(editor.TrySave(), editor.Error);
        await fixture.ReloadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var owner = new HistoryWindow(model, fixture.Logger.Object) { Width = 850, Height = 600 };
            var gear = owner.FindControl<Button>("_ManageCategories")!;
            var categories = owner.FindControl<ListBox>("_Categories")!;
            var settings = owner.FindControl<Border>("_HistorySettings")!;
            var content = owner.FindControl<Grid>("_MainContentGrid")!;
            var section = owner.FindControl<HistoryCategorySettingsView>("_CategorySettingsView")!;
            var list = section.FindControl<ListBox>("_Rows")!;
            Point Center(Control element) => element.TranslatePoint(new Rect(element.Bounds.Size).Center, owner)!.Value;
            void Click(Control element)
            {
                var point = Center(element);
                owner.MouseDown(point, MouseButton.Left);
                owner.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            try
            {
                owner.Show();
                Dispatcher.UIThread.RunJobs();
                Click(gear);
                owner.UpdateLayout();
                Assert.IsTrue(settings.IsEffectivelyVisible);
                Assert.IsFalse(content.IsEffectivelyVisible);
                Assert.IsTrue(categories.IsEffectivelyVisible);
                Assert.AreEqual(-1, categories.SelectedIndex);
                Assert.IsFalse(model.HasModalOperation);
                var checks = list.GetVisualDescendants().OfType<CheckBox>().ToArray();
                Click(checks.Single(check => check.DataContext is HistoryCategoryRow { Option.IsCustom: true }));
                Assert.IsFalse(model.Filters.Categories.Options.Any(option => option.IsCustom));
                Click(checks.Single(check => check.DataContext is HistoryCategoryRow { Option.Kind: HistoryFilterType.Image }));
                Assert.IsFalse(model.Filters.Categories.Options.Any(option => option.Kind == HistoryFilterType.Image));
                var from = list.ContainerFromIndex(2)!.TranslatePoint(new Point(15, 20), owner)!.Value;
                var to = Center(list.ContainerFromIndex(0)!);
                owner.MouseDown(from, MouseButton.Left);
                owner.MouseMove(to);
                owner.MouseUp(to, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(HistoryFilterType.Link, model.Filters.Categories.Options[0].Kind);
                var tabs = owner.FindControl<TabControl>("_SettingsTabs")!;
                Click(tabs.ContainerFromIndex(1)!);
                owner.UpdateLayout();
                Assert.IsTrue(owner.FindControl<HistoryShortcutSettingsView>("_ShortcutsView")!.IsEffectivelyVisible);
                Click(categories.ContainerFromIndex(0)!);
                Assert.IsTrue(content.IsEffectivelyVisible);
                Assert.IsFalse(settings.IsEffectivelyVisible);
                Assert.AreEqual(HistoryFilterType.Link, model.Filters.SelectedFilter);
                owner.KeyTextInput("link");
                Assert.AreEqual("link", model.Filters.SearchText);
                Click(gear);
                Assert.AreEqual(0, tabs.SelectedIndex);
                owner.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                owner.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(settings.IsEffectivelyVisible);
                Assert.IsTrue(owner.FindControl<TextBox>("_SearchTextBox")!.IsFocused);
                Assert.AreEqual(HistoryFilterType.Link, model.Filters.SelectedFilter);
                await fixture.ReloadAsync();
            }
            finally
            {
                owner.Close();
                owner.Content = null;
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task SettingsReuseTheEditorForTheZoomPrefixAndRegularShortcuts()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var owner = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object);

            void Click(Button button)
            {
                owner.UpdateLayout();
                var point = button.TranslatePoint(new Rect(button.Bounds.Size).Center, owner)!.Value;
                owner.MouseMove(point);
                owner.MouseDown(point, MouseButton.Left);
                owner.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }

            try
            {
                owner.Show();
                Dispatcher.UIThread.RunJobs();
                Click(owner.FindControl<Button>("_ManageCategories")!);
                owner.FindControl<TabControl>("_SettingsTabs")!.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                owner.UpdateLayout();
                var section = owner.FindControl<HistoryShortcutSettingsView>("_ShortcutsView")!;
                var rows = section.FindControl<ItemsControl>("_Rows")!;
                var zoom = rows.Items.OfType<HistoryShortcutSetting>()
                    .Single(setting => setting.Action == HistoryShortcutAction.ZoomPrefix);
                var zoomRow = rows.ContainerFromItem(zoom)!;
                Assert.IsTrue(zoomRow.GetVisualDescendants().OfType<TextBlock>()
                    .Any(label => label.Text == Strings.HistoryZoomPrefix));
                var prefix = zoomRow.GetVisualDescendants().OfType<HotkeyViewer>().Single();
                Assert.AreEqual(new Hotkey(ShortcutKey.Ctrl), prefix.Hotkey);
                var dialog = (HotkeyEditDialog)owner.Resources["HistoryShortcutEditor"]!;
                Button RowButton(HistoryShortcutAction action, string name) => rows.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is HistoryShortcutSetting setting && setting.Action == action
                        && AutomationProperties.GetName(button) == name);

                Button OpenEditor(HistoryShortcutAction action)
                {
                    var edit = RowButton(action, Strings.Edit);
                    edit.BringIntoView();
                    Click(edit);
                    Assert.IsTrue(fixture.ViewModel.HasModalOperation);
                    return dialog.GetVisualDescendants().OfType<Button>()
                        .Single(button => Equals(button.Content, Strings.Confirm));
                }

                async Task ConfirmAsync(Button confirm)
                {
                    Assert.IsTrue(confirm.IsEffectivelyEnabled);
                    Click(confirm);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    while (fixture.ViewModel.HasModalOperation)
                        await Task.Delay(10, timeout.Token);
                }

                void PressF4()
                {
                    owner.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
                    owner.KeyRelease(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
                }

                void PressZoomKey(Key key, PhysicalKey physical, string symbol, int expectedScale)
                {
                    owner.KeyPress(key, RawInputModifiers.Alt, physical, symbol);
                    owner.KeyRelease(key, RawInputModifiers.Alt, physical, symbol);
                    Assert.AreEqual(expectedScale, fixture.ViewModel.UiScalePercent);
                }

                var zoomConfirm = OpenEditor(HistoryShortcutAction.ZoomPrefix);
                Assert.AreEqual(prefix.Hotkey, dialog.GetVisualDescendants().OfType<HotkeyViewer>().Single().Hotkey);
                PressF4();
                Assert.IsFalse(zoomConfirm.IsEffectivelyEnabled);
                owner.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
                owner.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);
                await ConfirmAsync(zoomConfirm);
                Assert.AreEqual(new Hotkey(ShortcutKey.Alt), prefix.Hotkey);

                RowButton(HistoryShortcutAction.ZoomPrefix, Strings.Edit).Focus();
                owner.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
                PressZoomKey(Key.OemPlus, PhysicalKey.Equal, "=", 110);
                PressZoomKey(Key.OemMinus, PhysicalKey.Minus, "-", 100);
                PressZoomKey(Key.Subtract, PhysicalKey.NumPadSubtract, "-", 90);
                PressZoomKey(Key.Add, PhysicalKey.NumPadAdd, "+", 100);
                owner.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);

                var searchConfirm = OpenEditor(HistoryShortcutAction.Search);
                PressF4();
                await ConfirmAsync(searchConfirm);
                var shortcut = new Hotkey(ShortcutKey.F4);
                Assert.AreEqual(HistoryShortcutAction.Search, fixture.Config.GetConfig<HistoryShortcutConfig>().Match(shortcut));
                Click(RowButton(HistoryShortcutAction.Search, Strings.ResetToDefault));
                Assert.IsNull(fixture.Config.GetConfig<HistoryShortcutConfig>().Match(shortcut));
                Assert.IsTrue(section.IsEffectivelyVisible);
            }
            finally
            {
                owner.Close();
                owner.Content = null;
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task EditingCategorySavesMultipleTagsAndKeepsTheSelectedContentTypes()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        var model = fixture.ViewModel;
        await fixture.AddTagsAsync();
        await model.Filters.RefreshTagOptionsAsync();
        var editor = model.Filters.CreateCategoryEditor();
        editor.Name = "Project";
        editor.File = false;
        editor.Tags.Single(tag => tag.Name == "Red").Selected = true;
        Assert.IsTrue(editor.TrySave(), editor.Error);
        await fixture.ReloadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var owner = new Window { Width = 360, Height = 430 };
            try
            {
                owner.Show();
                var dialog = new HistoryCategoryDialog(model.Filters.CreateCategoryEditor(model.Filters.Categories.Selected.Custom));
                var result = dialog.ShowAsync(owner);
                Dispatcher.UIThread.RunJobs();
                var blue = dialog.GetVisualDescendants().OfType<ToggleButton>()
                    .Single(button => button.DataContext is HistoryCategoryEditorViewModel.Choice { Name: "Blue" });
                ((IToggleProvider)ControlAutomationPeer.CreatePeerForElement(blue)!).Toggle();
                dialog.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 1;
                var save = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton");
                ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(save)!).Invoke();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(FAContentDialogResult.Primary, await result.WaitAsync(TimeSpan.FromSeconds(5), token));
                var saved = model.Filters.Categories.Selected.Custom!;
                Assert.AreEqual(ProfileTypeFilter.Text | ProfileTypeFilter.Image, saved.Types);
                Assert.IsTrue(saved.MatchAllTags);
                string[] expectedTags = ["Red", "Blue"];
                CollectionAssert.AreEquivalent(expectedTags, saved.Tags);
                await fixture.ReloadAsync();
            }
            finally
            {
                owner.Close();
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task PreviewResetsTextScrollWhenSelectionChanges()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        var longText = string.Join(Environment.NewLine, Enumerable.Repeat("A long note", 60));
        fixture.Records[0].Text = longText;
        fixture.Records[1].Text = longText;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(() =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var panel = new PreviewPanel { ViewModel = fixture.ViewModel, SelectedItem = fixture.Records[0] };
            var window = new Window { Content = panel, Width = 370, Height = 330 };
            try
            {
                window.Show();
                window.UpdateLayout();
                var scroll = panel.FindControl<ScrollViewer>("_PreviewScrollViewer")!;
                scroll.ScrollToEnd();
                window.UpdateLayout();
                Assert.IsGreaterThan(0, scroll.Offset.Y);
                panel.SelectedItem = fixture.Records[1];
                window.UpdateLayout();
                Assert.AreEqual(0, scroll.Offset.Y);
            }
            finally
            {
                window.Content = null;
                window.Close();
            }
        }, token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThumbnailDoubleTapIsHandledBeforeRowAction(bool compact)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            fixture.ViewModel.ListMode = HistoryListMode.SingleLineWhenPreview;
            fixture.ViewModel.ShowPreviewPanel = compact;
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object);
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.png");
            try
            {
                using (var bitmap = new SKBitmap(40, 30))
                using (var data = bitmap.Encode(SKEncodedImageFormat.Png, 100))
                    File.WriteAllBytes(path, data.ToArray());
                window.Show();
                // Let the list apply its initial selection before inserting and previewing the new row.
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var record = new HistoryRecordVM(new HistoryRecord
                {
                    Hash = new string('A', 64),
                    Type = ProfileType.Image,
                    FilePath = [path]
                });
                fixture.Publish(record);
                fixture.ViewModel.Selection.SelectedItem = record;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var row = window.FindControl<ListBox>("_ListBox")!.ContainerFromIndex(0)!;
                var thumbnail = row.GetVisualDescendants().OfType<PreviewImage>().Single();
                await Task.WhenAll(window.GetVisualDescendants().OfType<PreviewImage>().Select(image => image.PendingLoad));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.IsNotNull(thumbnail.Source);
                Assert.AreSame(record, fixture.ViewModel.Selection.SelectedItem);
                File.Delete(path); // Keep the rendered thumbnail without launching a system viewer.
                bool? handled = null;
                row.AddHandler(InputElement.DoubleTappedEvent, (_, e) =>
                {
                    handled = e.Handled;
                    e.Handled = true;
                }, handledEventsToo: true);

                bool? DoubleTapCenter(Control control)
                {
                    handled = null;
                    var point = control.TranslatePoint(new Rect(control.Bounds.Size).Center, window)!.Value;
                    window.MouseMove(point);
                    for (var i = 0; i < 2; i++)
                    {
                        window.MouseDown(point, MouseButton.Left);
                        window.MouseUp(point, MouseButton.Left);
                    }
                    return handled;
                }

                Assert.IsTrue(DoubleTapCenter(thumbnail));
                Assert.IsFalse(DoubleTapCenter(row));
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
                File.Delete(path);
            }
            return true;
        }, token);
    }

    private static void WritePng(string path, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    private static PreviewImage ThumbnailAt(ListBox list, int index)
    {
        var container = list.ContainerFromIndex(index);
        Assert.IsNotNull(container);
        return container.GetVisualDescendants().OfType<PreviewImage>().Single();
    }

    [TestMethod]
    [DataRow(false, 2432, 140, 128, 88)]
    [DataRow(false, 140, 2432, 128, 88)]
    [DataRow(false, 5120, 128, 2560, 64)]
    [DataRow(true, 2432, 140, 128, 140)]
    [DataRow(true, 140, 2432, 140, 244)]
    [DataRow(true, 4320, 360, 128, 244)]
    [DataRow(true, 800, 6000, 328, 244)]
    public async Task ThumbnailFillsTheDisplayWithinTheDecodeLimit(
        bool gallery, int width, int height, int minWidth, int minHeight)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryListImageLoadingTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object);
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.png");
            try
            {
                WritePng(path, width, height);
                window.Show();
                window.SetRenderScaling(2);
                if (gallery)
                {
                    fixture.ViewModel.ShowPreviewPanel = false;
                    fixture.ViewModel.Filters.SelectedFilter = HistoryFilterType.Image;
                    await fixture.ReloadAsync();
                }
                Dispatcher.UIThread.RunJobs();
                fixture.Publish(new HistoryRecordVM(new HistoryRecord
                {
                    Hash = new string('A', 64),
                    Type = ProfileType.Image,
                    FilePath = [path]
                }));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var list = window.FindControl<ListBox>("_ListBox")!;
                var thumbnail = ThumbnailAt(list, 0);
                await thumbnail.PendingLoad;
                window.UpdateLayout();
                Assert.IsNotNull(thumbnail.Source);
                Assert.AreEqual(gallery ? 122d : 44d, thumbnail.Bounds.Height, 0.01);
                var pixels = thumbnail.Source.Frames.Single().PixelSize;
                TestContext.WriteLine($"Decoded {width}x{height} to {pixels.Width}x{pixels.Height} at 2x.");
                Assert.IsGreaterThanOrEqualTo(minWidth, pixels.Width);
                Assert.IsGreaterThanOrEqualTo(minHeight, pixels.Height);
                Assert.IsLessThanOrEqualTo(gallery ? 5120 : 2560, Math.Max(pixels.Width, pixels.Height));
                Assert.IsLessThanOrEqualTo(6 * 1024 * 1024, pixels.Width * pixels.Height * 4);
                return true;
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
                File.Delete(path);
            }
        }, token);
    }

    [TestMethod]
    public async Task GalleryArrowsFollowTheCurrentLayoutAndKeepSearchTextEditable()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadGalleryAsync(40);
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object) { Width = 1100, Height = 660 };
            fixture.AttachWindow(window);
            var list = window.FindControl<ListBox>("_ListBox")!;
            var search = window.FindControl<TextBox>("_SearchTextBox")!;
            void Press(Key key, PhysicalKey physical)
            {
                window.KeyPress(key, RawInputModifiers.None, physical, null);
                window.KeyRelease(key, RawInputModifiers.None, physical, null);
                window.UpdateLayout();
            }

            int FirstRowCount() => list.GetRealizedContainers().Count(tile => tile.Bounds.Y == list.ContainerFromIndex(0)!.Bounds.Y);

            try
            {
                window.Show();
                window.FocusSearch();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                list.SelectedIndex = 0;
                var columns = FirstRowCount();
                Assert.IsGreaterThan(1, columns);
                Press(Key.Right, PhysicalKey.ArrowRight);
                Assert.AreEqual(1, list.SelectedIndex);
                Press(Key.Down, PhysicalKey.ArrowDown);
                Assert.AreEqual(columns + 1, list.SelectedIndex);
                Press(Key.Left, PhysicalKey.ArrowLeft);
                Assert.AreEqual(columns, list.SelectedIndex);
                Press(Key.Up, PhysicalKey.ArrowUp);
                Assert.AreEqual(0, list.SelectedIndex);

                fixture.ViewModel.UiScalePercent = 150;
                window.UpdateLayout();
                var scaledColumns = FirstRowCount();
                Assert.IsLessThan(columns, scaledColumns);
                for (var row = 1; row <= 5; row++)
                    Press(Key.Down, PhysicalKey.ArrowDown);
                Assert.AreEqual(5 * scaledColumns, list.SelectedIndex);
                CollectionAssert.Contains(HistoryWindow.GetVisibleHistoryRecords(list).ToArray(), list.SelectedItem);

                window.KeyTextInput("abc");
                Press(Key.Left, PhysicalKey.ArrowLeft);
                Assert.AreEqual(2, search.CaretIndex);
                Press(Key.Right, PhysicalKey.ArrowRight);
                Assert.AreEqual(3, search.CaretIndex);
                await fixture.ReloadAsync();
            }
            finally
            {
                window.Close();
                window.Content = null;
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task GalleryOffersCopyOnHoverAndShowsProgressInPlaceOfTransferActions()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        fixture.SetFilterWithoutReload(HistoryFilterType.Image);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(() =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var model = fixture.ViewModel;
            model.Transfers.EnableSyncHistory = true;
            var window = new HistoryWindow(model, fixture.Logger.Object);
            try
            {
                window.Show();
                var record = new HistoryRecordVM(new HistoryRecord { Type = ProfileType.Image, Hash = new string('A', 64) });
                fixture.Publish(record);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var list = window.FindControl<ListBox>("_ListBox")!;
                var tile = list.ContainerFromItem(record)!;
                var buttons = tile.GetVisualDescendants().OfType<Button>().ToArray();
                Button Action(string name) => buttons.Single(button => AutomationProperties.GetName(button) == name);
                Point Center(Control control) => control.TranslatePoint(new Rect(control.Bounds.Size).Center, window)!.Value;

                var copy = Action(Strings.Copy);
                var star = Action(Strings.HistoryMultiSelectStar);
                var upload = Action(Strings.Upload);
                Assert.IsFalse(copy.IsEffectivelyVisible);
                Assert.IsFalse(star.IsEffectivelyVisible);
                Assert.IsTrue(upload.IsEffectivelyVisible);
                var transferPosition = Center(upload);
                window.MouseMove(Center(tile));
                window.UpdateLayout();
                Assert.IsTrue(copy.IsEffectivelyVisible);
                Assert.IsTrue(star.IsEffectivelyVisible);
                var starPosition = Center(star);
                Assert.IsTrue(starPosition.X < Center(tile).X && starPosition.Y < Center(tile).Y);
                Assert.IsTrue(transferPosition.X < Center(tile).X && Center(copy).X > Center(tile).X);
                Assert.IsTrue(transferPosition.Y > Center(tile).Y && Center(copy).Y > Center(tile).Y);
                window.MouseMove(Center(copy));
                Assert.IsTrue(copy.IsEffectivelyVisible);
                window.MouseMove(default);
                Assert.IsFalse(copy.IsEffectivelyVisible);
                Assert.IsFalse(star.IsEffectivelyVisible);
                record.Stared = true;
                window.UpdateLayout();
                Assert.IsTrue(star.IsEffectivelyVisible);
                Assert.AreEqual(starPosition, Center(star));
                Assert.IsFalse(copy.IsEffectivelyVisible);
                window.MouseMove(starPosition);
                Assert.IsTrue(star.IsPointerOver);
                record.Stared = false;
                Assert.IsTrue(star.IsEffectivelyVisible);
                window.MouseMove(default);
                Assert.IsFalse(star.IsEffectivelyVisible);

                record.IsUploading = true;
                record.UploadProgress = 42;
                window.UpdateLayout();
                Assert.IsFalse(upload.IsEffectivelyVisible);
                var cancel = Action(Strings.CancelUpload);
                Assert.IsTrue(cancel.IsEffectivelyVisible);
                Assert.AreEqual(transferPosition, Center(cancel));
                Assert.AreEqual(42d, cancel.GetVisualDescendants().OfType<FAProgressRing>().Single().Value);

                record.IsUploading = false;
                record.SyncState = SyncStatus.ServerOnly;
                record.IsLocalFileReady = false;
                window.MouseMove(Center(tile));
                window.UpdateLayout();
                Assert.IsFalse(copy.IsEffectivelyVisible);
                Assert.IsTrue(Action(Strings.Download).IsEffectivelyVisible);
                Assert.AreEqual(transferPosition, Center(Action(Strings.Download)));
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
        }, token);
    }

    [TestMethod]
    [DataRow(50)]
    [DataRow(80)]
    [DataRow(100)]
    [DataRow(125)]
    [DataRow(200)]
    public async Task GalleryKeepsOnlyNearbyTilesAndRebindsImagesAcrossScrollJumps(int scale)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryListImageLoadingTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object) { Width = 1100, Height = 660 };
            var list = window.FindControl<ListBox>("_ListBox")!;
            var directory = Directory.CreateTempSubdirectory("history-gallery-");
            var landscape = Path.Combine(directory.FullName, "landscape.png");
            var portrait = Path.Combine(directory.FullName, "portrait.png");
            try
            {
                fixture.ViewModel.UiScalePercent = scale;
                WritePng(landscape, 40, 30);
                WritePng(portrait, 30, 40);
                window.Show();
                fixture.ViewModel.Filters.SelectedFilter = HistoryFilterType.Image;
                await fixture.ReloadAsync();
                var now = DateTime.UtcNow;
                const int count = 399; // Leave a partial final row.
                for (var i = 0; i < count; i++)
                {
                    fixture.Publish(new HistoryRecordVM(new HistoryRecord
                    {
                        Hash = i.ToString("D64"),
                        Type = ProfileType.Image,
                        Timestamp = now.AddSeconds(-i),
                        Size = 1024,
                        FilePath = [i < count / 2 ? landscape : portrait]
                    }));
                }

                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var scroll = list.FindDescendantOfType<ScrollViewer>()!;
                var firstRow = list.ContainerFromIndex(0)!.Bounds.Y;
                var columns = list.GetRealizedContainers().Count(tile => tile.Bounds.Y == firstRow);
                var rowHeight = list.ContainerFromIndex(columns)!.Bounds.Y - firstRow;
                var screen = scroll.Viewport.Height;
                // The viewport and a screen on either side may straddle an extra row.
                var maxTiles = ((int)Math.Ceiling(3 * screen / rowHeight) + 1) * columns;

                void AssertOutlinedTiles(params HistoryRecordVM[] expected)
                {
                    var outlined = list.GetRealizedContainers()
                        .Where(tile => tile.GetVisualDescendants().OfType<Border>().Any(border =>
                            border.IsEffectivelyVisible && border.BorderBrush is not null &&
                            border.BorderThickness == new Thickness(2) && border.Bounds.Size == tile.Bounds.Size))
                        .Select(tile => tile.DataContext).ToArray();
                    CollectionAssert.AreEquivalent(expected, outlined);
                }

                async Task CheckTileAsync(int index)
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var images = list.GetVisualDescendants().OfType<PreviewImage>().ToArray();
                    Assert.IsLessThanOrEqualTo(maxTiles, images.Length);
                    await Task.WhenAll(images.Select(image => image.PendingLoad));
                    var record = fixture.Records[index];
                    var tile = ThumbnailAt(list, index);
                    Assert.AreSame(record, tile.DataContext);
                    Assert.IsTrue(HistoryWindow.GetVisibleHistoryRecords(list).Any(item => ReferenceEquals(item, record)));
                    var labels = list.ContainerFromIndex(index)!.GetVisualDescendants().OfType<TextBlock>().ToArray();
                    var name = labels.Single(label => label.Text == Path.GetFileName(record.PreviewImage));
                    var size = labels.Single(label => label.Text == "1 KB");
                    Assert.IsLessThan(0d, name.TranslatePoint(default, size)!.Value.Y);
                    foreach (var image in images)
                    {
                        var item = (HistoryRecordVM)image.DataContext!;
                        Assert.AreEqual(item.PreviewImage, image.FilePath);
                        Assert.IsNotNull(image.Source);
                        var expected = item.PreviewImage == landscape ? new PixelSize(40, 30) : new PixelSize(30, 40);
                        Assert.AreEqual(expected, image.Source.Frames.Single().PixelSize);
                    }
                }

                await CheckTileAsync(0);
                list.SelectedIndex = 0;
                window.UpdateLayout();
                AssertOutlinedTiles(fixture.Records[0]);
                // Include the partially visible bottom row and a full screen beyond it.
                var prefetchHeight = 2 * screen;
                int FirstTileBelow(double y) => (int)Math.Ceiling(y / rowHeight) * columns;
                var nextScreenEnd = FirstTileBelow(prefetchHeight) - 1;
                Assert.AreEqual(nextScreenEnd + 1, ((IHistoryWindow)window).GetPrefetchItemCount(0, screen));
                var preloaded = ThumbnailAt(list, nextScreenEnd).Source;
                Assert.IsNotNull(preloaded);
                scroll.Offset = new Vector(0, screen);
                await CheckTileAsync(FirstTileBelow(screen));
                Assert.AreSame(preloaded, ThumbnailAt(list, nextScreenEnd).Source);

                scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y / 2);
                await CheckTileAsync(FirstTileBelow(scroll.Offset.Y));
                AssertOutlinedTiles();
                var above = (int)Math.Floor((scroll.Offset.Y - screen) / rowHeight) * columns;
                var below = FirstTileBelow(scroll.Offset.Y + prefetchHeight) - 1;
                Assert.IsNotNull(ThumbnailAt(list, above).Source);
                Assert.IsNotNull(ThumbnailAt(list, below).Source);

                scroll.ScrollToEnd();
                await CheckTileAsync(count - 1);
                scroll.ScrollToHome();
                await CheckTileAsync(0);
                list.SelectedIndex = count - 1;
                window.ScrollToSelectedItem();
                await CheckTileAsync(count - 1);
                Assert.AreSame(fixture.Records[^1], fixture.ViewModel.Selection.SelectedItem);
                AssertOutlinedTiles(fixture.Records[^1]);

                // Inserting a new record while the selected tiles are offscreen shifts all their indices.
                var last = fixture.Records[^1];
                var other = fixture.Records[^3];
                fixture.ViewModel.Selection.HandleRecordClick(other, ctrlPressed: true, shiftPressed: false);
                scroll.ScrollToHome();
                await CheckTileAsync(0);
                var originalFirst = ThumbnailAt(list, 0);
                fixture.Publish(new HistoryRecordVM(new HistoryRecord
                {
                    Hash = new string('B', 64),
                    Type = ProfileType.Image,
                    Timestamp = now.AddMinutes(1),
                    FilePath = [landscape]
                }));
                window.UpdateLayout();
                Assert.AreSame(originalFirst, ThumbnailAt(list, 1));
                list.ScrollIntoView(last);
                await CheckTileAsync(count);
                Assert.AreSame(last, fixture.Records[count]);
                var checkedRecords = list.GetRealizedContainers().OfType<ListBoxItem>()
                    .Where(item => item.IsSelected).Select(item => item.DataContext).ToArray();
                CollectionAssert.AreEquivalent(new object[] { last, other }, checkedRecords);
                AssertOutlinedTiles(last, other);
                return true;
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
                directory.Delete(recursive: true);
            }
        }, token);
    }

    [TestMethod]
    public async Task ListModeSubmenuOpensOnHoverAndKeepsExactlyOneSelection()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var model = fixture.ViewModel;
            var window = new HistoryWindow(model, fixture.Logger.Object);
            var button = window.FindControl<Button>("_MenuButton")!;
            var menu = (FAMenuFlyout)button.Flyout!;
            var submenu = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.HistoryListMode);
            var options = submenu.Items.OfType<FARadioMenuFlyoutItem>().ToArray();
            async Task<(TopLevel Top, Point Center)> HoverAsync(Control item)
            {
                // A newly attached popup can still be at the origin until its first rendered frame.
                for (var frame = 0; frame < 100; frame++)
                {
                    await Task.Delay(20, token);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();
                    if (TopLevel.GetTopLevel(item) is not { } top)
                        continue;
                    var center = item.TranslatePoint(new Rect(item.Bounds.Size).Center, top)!.Value;
                    if (top.InputHitTest(center) is Visual hit && hit.GetSelfAndVisualAncestors().Contains(item))
                    {
                        top.MouseMove(center);
                        return (top, center);
                    }
                }
                throw new TimeoutException($"Menu item {item} did not become clickable.");
            }

            try
            {
                window.Show();
                model.ListMode = HistoryListMode.MultiLine;
                Assert.AreEqual(Strings.HistoryListMultiLine, options.Single(item => item.IsChecked).Text);
                var target = options.Single(item => item.Text == Strings.HistoryListSingleLine);
                for (var click = 0; click < 2; click++)
                {
                    menu.ShowAt(button);
                    await HoverAsync(submenu);
                    var (popup, point) = await HoverAsync(target);
                    popup.MouseDown(point, MouseButton.Left);
                    popup.MouseUp(point, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(HistoryListMode.SingleLine, model.ListMode);
                    Assert.AreSame(target, options.Single(item => item.IsChecked));
                }
                model.ListMode = HistoryListMode.SingleLineWhenPreview;
                Assert.AreEqual(Strings.HistoryListSingleLineWhenPreview, options.Single(item => item.IsChecked).Text);
            }
            finally
            {
                menu.Hide();
                window.Hide();
                window.Content = null;
                window.Close();
            }
            return true;
        }, token);
    }

    [TestMethod]
    public async Task ImageCategoryTilesResizeAndSwitchBackToRows()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.AddTagsAsync();
        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryListImageLoadingTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var model = fixture.ViewModel;
            var window = new HistoryWindow(model, fixture.Logger.Object);
            var list = window.FindControl<ListBox>("_ListBox")!;
            var categories = window.FindControl<ListBox>("_Categories")!;
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.png");
            try
            {
                WritePng(path, 40, 30);

                window.Show();
                void Layout()
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                }

                async Task<Size> FirstThumbnailSizeAsync()
                {
                    Layout();
                    var image = ThumbnailAt(list, 0);
                    await image.PendingLoad;
                    Layout();
                    Assert.IsNotNull(image.Source);
                    return image.Bounds.Size;
                }

                model.Selection.SelectedItem = fixture.Records[0];
                Layout();
                Assert.IsTrue(list.GetVisualDescendants().OfType<RecordControlBar>().Any(bar => bar.ViewModel == model));
                var refresh = window.GetVisualDescendants().OfType<Button>().Single(button => button.Command == model.Browser.RefreshCommand);
                var ring = refresh.GetVisualDescendants().OfType<FAProgressRing>().Single();
                model.Browser.IsSyncing = true;
                categories.SelectedItem = model.Filters.Categories.Options.Single(option => option.Kind == HistoryFilterType.Image);
                await fixture.ReloadAsync();
                Layout();
                Assert.IsTrue(ring.IsEffectivelyVisible && ring.IsActive);
                Assert.IsFalse(model.Browser.IsEmpty);
                model.Browser.IsSyncing = false;
                Layout();
                Assert.IsFalse(ring.IsVisible || ring.IsActive);
                Assert.IsTrue(model.Browser.IsEmpty);
                for (var i = 0; i < 24; i++)
                {
                    fixture.Publish(new HistoryRecordVM(new HistoryRecord
                    {
                        Hash = i.ToString("D64"),
                        Type = ProfileType.Image,
                        Title = $"Image {i}",
                        FilePath = [path]
                    }));
                }

                model.Selection.SelectedItem = fixture.Records[0];
                Assert.IsFalse(model.Browser.IsEmpty);
                Assert.AreEqual(122d, (await FirstThumbnailSizeAsync()).Height);
                var first = (ListBoxItem)list.ContainerFromIndex(0)!;
                var second = (ListBoxItem)list.ContainerFromIndex(1)!;
                Assert.AreEqual(first.Bounds.Y, second.Bounds.Y);
                Assert.IsGreaterThan(first.Bounds.X, second.Bounds.X);
                var width = first.Bounds.Width;
                window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                window.Width = 590;
                model.ListMode = HistoryListMode.MultiLine;
                model.ShowPreviewPanel = true;
                Layout();
                Assert.IsGreaterThan(0, window.FindControl<PreviewPanel>("_PreviewPanel")!.Bounds.Width);
                var narrow = list.ContainerFromIndex(0)!;
                Assert.AreNotEqual(width, narrow.Bounds.Width);
                Assert.IsGreaterThan(narrow.Bounds.Y, list.ContainerFromIndex(1)!.Bounds.Y);
                Assert.AreEqual(122d, ThumbnailAt(list, 0).Bounds.Height);

                var selected = model.Selection.SelectedItem;
                model.ListMode = HistoryListMode.SingleLineWhenPreview;
                Assert.AreEqual(new Size(30, 30), await FirstThumbnailSizeAsync());
                Assert.IsNull(((IHistoryWindow)window).GetPrefetchItemCount(0, list.Bounds.Height));
                var compactRow = list.ContainerFromIndex(0)!;
                Assert.IsGreaterThan(compactRow.Bounds.Y, list.ContainerFromIndex(1)!.Bounds.Y);
                Assert.AreSame(selected, model.Selection.SelectedItem);

                model.ListMode = HistoryListMode.MultiLine;
                Assert.AreEqual(122d, (await FirstThumbnailSizeAsync()).Height);
                model.ListMode = HistoryListMode.SingleLineWhenPreview;
                Assert.AreEqual(new Size(30, 30), await FirstThumbnailSizeAsync());
                model.ShowPreviewPanel = false;
                Layout();
                Assert.AreEqual(list.ContainerFromIndex(0)!.Bounds.Y, list.ContainerFromIndex(1)!.Bounds.Y);
                Assert.AreSame(selected, model.Selection.SelectedItem);
                model.ListMode = HistoryListMode.SingleLine;
                Assert.AreEqual(new Size(30, 30), await FirstThumbnailSizeAsync());
                model.ShowPreviewPanel = true;
                Assert.AreEqual(new Size(30, 30), await FirstThumbnailSizeAsync());
                model.ShowPreviewPanel = false;
                model.ListMode = HistoryListMode.MultiLine;
                Assert.AreEqual(122d, (await FirstThumbnailSizeAsync()).Height);
                model.Filters.SelectedFilter = HistoryFilterType.All;
                await fixture.ReloadAsync();
                Layout();
                Assert.IsGreaterThan(list.ContainerFromIndex(0)!.Bounds.Y, list.ContainerFromIndex(1)!.Bounds.Y);

                var record = new HistoryRecordVM(new HistoryRecord
                {
                    Hash = new string('A', 64),
                    Type = ProfileType.Image,
                    FilePath = [path],
                    IsLocalFileReady = false,
                    SyncStatus = HistorySyncStatus.Synced
                });
                fixture.Publish(record);
                Layout();
                var row = list.ContainerFromIndex(0)!;
                var thumbnail = row.GetVisualDescendants().OfType<PreviewImage>().Single();
                var placeholder = row.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Name == "RowImagePlaceholder");
                Assert.IsTrue(placeholder.IsEffectivelyVisible);
                record.IsLocalFileReady = true;
                Layout();
                await thumbnail.PendingLoad;
                Layout();
                Assert.IsNotNull(thumbnail.Source);
                Assert.IsTrue(thumbnail.IsEffectivelyVisible);
                Assert.IsFalse(placeholder.IsEffectivelyVisible);
                model.ListMode = HistoryListMode.SingleLineWhenPreview;
                model.ShowPreviewPanel = true;
                Layout();
                Assert.IsTrue(thumbnail.IsEffectivelyVisible);
                Assert.IsNotNull(thumbnail.Source);
                Assert.IsFalse(placeholder.IsEffectivelyVisible);
                Assert.AreEqual(new Size(30, 30), thumbnail.Bounds.Size);
                model.ShowPreviewPanel = false;
                Layout();
                Assert.AreEqual(new Size(64, 44), thumbnail.Bounds.Size);
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
                File.Delete(path);
            }
            return true;
        }, token);
    }
}
