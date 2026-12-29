using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels;
using System.Globalization;

namespace SyncClipboard.Test.Client.History;

[TestClass]
public class HistoryFileNameTests
{
    [TestMethod]
    public void FittingPreservesWholeGraphemesAndUsesRenderedWidths()
    {
        const string file = "👩‍💻报告草稿e\u0301";
        static double Measure(string text) => new StringInfo(text).LengthInTextElements + text.Count(c => c == '报');

        Assert.AreEqual("👩‍💻...e\u0301", HistoryFileName.Fit(file, 6, Measure));
        Assert.AreEqual(file, HistoryFileName.Fit(file, Measure(file), Measure));
    }

    [TestMethod]
    public void GroupFitsEachNameIndependentlyAndKeepsTheExtensionWhenSpaceIsTight()
    {
        var names = HistoryFileName.Fit("short.js\r\nannual-report.xlsx\nphotograph.jpg", 9, text => text.Length);

        Assert.AreEqual(string.Join(Environment.NewLine, "short.js", "an...xlsx", "pho...jpg"), names);
    }

    [TestMethod]
    public void LongNamesStillHaveTheirSuffixAfterApplyingTheListTextLimit()
    {
        var name = "Project-" + new string('a', 600) + "-2025.pdf";
        var visible = Converter.LimitHistoryListText($"\n{name}\nsecond.pdf", isCompactListMode: true, isFileName: true);

        Assert.StartsWith("Project-", visible);
        Assert.EndsWith("-2025.pdf", visible);
        Assert.IsLessThanOrEqualTo(500, visible.Length);
    }
}
