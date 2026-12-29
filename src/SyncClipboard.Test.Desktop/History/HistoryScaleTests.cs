using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Desktop.Views;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Desktop.History;

[TestClass]
[DoNotParallelize]
public class HistoryScaleTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ScaleChangesVisibleRowsAndToolbarWhileKeepingTheWindowAndSelection()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryListImageLoadingTests));
        await session.Dispatch(() =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var model = fixture.ViewModel;
            var window = new HistoryWindow(model, fixture.Logger.Object) { Width = 1100, Height = 660 };
            var list = window.FindControl<ListBox>("_ListBox")!;
            var search = window.FindControl<TextBox>("_SearchTextBox")!;
            var menu = (FAMenuFlyout)window.FindControl<Button>("_MenuButton")!.Flyout!;
            var submenus = menu.Items.OfType<FAMenuFlyoutSubItem>();
            var scales = submenus.Single(item => item.Text == Strings.HistoryUiScale);
            var modes = submenus.Single(item => item.Text == Strings.HistoryListMode);
            double Height(Control control) => control.TranslatePoint(new Point(0, control.Bounds.Height), window)!.Value.Y
                - control.TranslatePoint(default, window)!.Value.Y;

            int Scale(int percent)
            {
                model.UiScalePercent = percent;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.AreEqual($"{percent}%", scales.Items.OfType<FARadioMenuFlyoutItem>().Single(i => i.IsChecked).Text);
                Assert.AreEqual(1, modes.Items.OfType<FARadioMenuFlyoutItem>().Count(i => i.IsChecked));
                Assert.AreEqual(percent, fixture.RuntimeConfig.GetConfig<HistoryWindowConfig>().UiScalePercent);
                Assert.AreEqual(new Size(1100, 660), window.Bounds.Size);
                var visible = HistoryWindow.GetVisibleHistoryRecords(list);
                Assert.Contains(fixture.Records[2], visible);
                Assert.AreSame(fixture.Records[2], list.SelectedItem);
                return visible.Count;
            }

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                list.SelectedIndex = 2;
                var normal = Scale(100);
                var rowHeight = Height(list.ContainerFromIndex(2)!);
                var searchHeight = Height(search);
                Assert.IsGreaterThan(normal, Scale(80));
                Assert.AreEqual(rowHeight * 0.8, Height(list.ContainerFromIndex(2)!), 1);
                Assert.AreEqual(searchHeight * 0.8, Height(search), 1);
                Assert.IsLessThan(normal, Scale(125));
                Assert.AreEqual(rowHeight * 1.25, Height(list.ContainerFromIndex(2)!), 1);
                Assert.AreEqual(searchHeight * 1.25, Height(search), 1);
                Assert.IsGreaterThan(normal, Scale(50));
                if (OperatingSystem.IsMacOS())
                    Assert.IsGreaterThanOrEqualTo(80, search.TranslatePoint(default, window)!.Value.X);
                Assert.IsLessThan(normal, Scale(200));
                Assert.AreEqual(searchHeight * 2, Height(search), 1);
                Assert.AreEqual(normal, Scale(100));

                // At high zoom the last visible row would be below the new viewport at its old offset.
                var last = HistoryWindow.GetVisibleHistoryRecords(list)[^1];
                list.SelectedItem = last;
                model.UiScalePercent = 125;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Contains(last, HistoryWindow.GetVisibleHistoryRecords(list));
            }
            finally
            {
                window.Close();
                window.Content = null;
            }
        }, token);
    }
}
