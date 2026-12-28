using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentAvalonia.Styling;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Desktop.Views;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Desktop.History;

[TestClass]
[DoNotParallelize]
public class HistorySplitterTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DragSavesOnceAndNarrowingTheWindowPreservesThePreferredWidth(bool loseCapture)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        fixture.ViewModel.ShowPreviewPanel = true;
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryBrowserTests));
        await session.Dispatch(() =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            var window = new HistoryWindow(fixture.ViewModel, fixture.Logger.Object) { Width = 950 };
            var list = window.FindControl<ListBox>("_ListBox")!;
            var splitter = window.FindControl<Border>("_PreviewSplitter")!;
            IPointer? pointer = null;
            splitter.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, RoutingStrategies.Tunnel);
            Point Grip() => splitter.TranslatePoint(new Rect(splitter.Bounds.Size).Center, window)!.Value;
            void Resize(double width)
            {
                window.Width = width;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            try
            {
                window.Show();
                window.UpdateLayout();
                var start = Grip();
                var end = start + new Vector(50, 0);
                var expected = list.Width + 50;
                var writes = 0;
                fixture.RuntimeConfig.ConfigChanged += () => writes++;
                window.MouseMove(start);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(start + new Vector(25, 0));
                window.MouseMove(end);
                Assert.AreEqual(expected, list.Width);
                Assert.AreEqual(0, writes);
                if (loseCapture)
                {
                    Assert.IsNotNull(pointer);
                    pointer.Capture(null);
                    Assert.AreEqual(1, writes);
                }
                window.MouseUp(end, MouseButton.Left);
                Assert.AreEqual(1, writes);
                Assert.AreEqual((int)expected, fixture.RuntimeConfig.GetConfig<HistoryWindowConfig>().ListViewWidth);

                Resize(540);
                Assert.IsLessThan(expected, list.Width);
                window.MouseDown(Grip(), MouseButton.Left);
                window.MouseUp(Grip(), MouseButton.Left);
                Resize(950);
                Assert.AreEqual(expected, list.Width);
                return true;
            }
            finally
            {
                window.Hide();
                window.Content = null;
                window.Close();
            }
        }, token);
    }
}
