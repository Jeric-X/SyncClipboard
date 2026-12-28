using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using SyncClipboard.Desktop.Controls;

namespace SyncClipboard.Test.Desktop.History;

[TestClass]
[DoNotParallelize]
public class HistoryTextBlockTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ResizingAndRebindingRecomputeFromTheUnmodifiedName()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(HistoryListImageLoadingTests));
        await session.Dispatch(() =>
        {
            var name = "Project-" + new string('a', 80) + "-2025.pdf";
            var control = new HistoryTextBlock { Text = name, FontSize = 13, TrimMiddle = true };
            var label = (TextBlock)control.Child!;
            var narrow = new Size(150, 40);

            control.Measure(narrow);
            Assert.StartsWith("Pro", label.Text!);
            Assert.Contains("...", label.Text!);
            Assert.EndsWith(".pdf", label.Text!);
            Assert.AreEqual(name, control.Text);

            control.Measure(Size.Infinity);
            Assert.AreEqual(name, label.Text);
            control.Measure(narrow);
            control.TrimMiddle = false;
            control.Measure(narrow);
            Assert.AreEqual(name, label.Text);

            control.Text = "new.png";
            control.TrimMiddle = true;
            control.Measure(narrow);
            Assert.AreEqual("new.png", label.Text);
        }, TestContext.CancellationTokenSource.Token);
    }
}
