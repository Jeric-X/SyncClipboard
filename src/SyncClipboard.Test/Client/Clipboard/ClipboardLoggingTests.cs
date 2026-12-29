using Moq;
using SyncClipboard.Core.Models;
using SyncClipboard.Shared;

namespace SyncClipboard.Test.Client.Clipboard;

[TestClass]
public class ClipboardLoggingTests
{
    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, true)]
    public void DefaultAndExcludedLogsContainOnlyMetadata(bool diagnoseMode, bool excludeSync, bool excludeHistory)
    {
        var meta = new ClipboardMetaInfomation
        {
            Text = "private-text",
            Html = "<b>private-html</b>",
            Files = ["private-file"],
            Image = Mock.Of<IClipboardImage>(),
            Owner = new WindowInfo { WindowTitle = "private-title", ProcessName = "private-process", ExecutableName = "private-app" },
            OriginalType = "private-type",
            ExcludeForSync = excludeSync,
            ExcludeForHistory = excludeHistory
        };

        var log = meta.ToLogString(diagnoseMode);

        Assert.DoesNotContain("private", log);
        Assert.DoesNotContain("private", meta.ToString());
        Assert.Contains($"TextLength={meta.Text.Length}", log);
        Assert.Contains($"HtmlLength={meta.Html.Length}", log);
        Assert.Contains("FileCount=1", log);
        Assert.Contains("HasImage=True", log);
    }

    [TestMethod]
    public void DiagnoseModeLimitsPreviewsToOneLineAndPreservesTheClipboard()
    {
        string text = "first\r\nsecond" + new string('x', 100) + "tail";
        var meta = new ClipboardMetaInfomation { Text = text, Html = "<p>" + text + "</p>", Files = ["first.txt", "second.txt"] };

        var log = meta.ToLogString(diagnoseMode: true);

        Assert.Contains("first second", log);
        Assert.Contains("<p>", log);
        Assert.Contains("first.txt", log);
        Assert.DoesNotContain("second.txt", log);
        Assert.DoesNotContain("tail", log);
        Assert.DoesNotContain("\n", log);
        Assert.AreEqual(text, meta.Text);
    }
}
