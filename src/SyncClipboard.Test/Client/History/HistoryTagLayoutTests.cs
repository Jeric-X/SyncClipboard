using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Test.Client.History;

[TestClass]
public class HistoryTagLayoutTests
{
    [TestMethod]
    public void ExpansionFitsTheTallestChipAndStopsAtThreeRows()
    {
        var layout = new HistoryTagLayout();
        var tag = new HistoryTagFilter("Work", 1, false, _ => { });
        layout.Begin(0, 180, 32, 120);
        layout.Add(tag, 0, 0, 80, 28);
        layout.Add(tag, 90, 0, 80, 32);
        Assert.AreEqual((false, double.PositiveInfinity), layout.Measure(false));

        layout.Add(tag, 0, 38, 80, 70);
        Assert.AreEqual((true, 32d), layout.Measure(false));
        Assert.AreEqual((true, double.PositiveInfinity), layout.Measure(true));

        layout.Add(tag, 0, 76, 80, 106);
        layout.Add(tag, 90, 76, 80, 108);
        layout.Add(tag, 0, 114, 80, 146);
        Assert.AreEqual((true, 108d), layout.Measure(true));
    }

    [TestMethod]
    public void ReversingWheelDiscardsPartialStepAndNeverClipsTheLastRow()
    {
        var layout = new HistoryTagLayout();
        var tag = new HistoryTagFilter("Work", 1, false, _ => { });
        layout.Begin(38, 100, 70, 76);
        for (var y = 0; y <= 114; y += 38)
            layout.Add(tag, 0, y, 80, y + 32);

        Assert.IsNull(layout.ScrollByWheel(0.8));
        Assert.IsNull(layout.ScrollByWheel(-0.4));
        Assert.AreEqual(76d, layout.ScrollByWheel(-0.6));
        Assert.AreEqual(76d, layout.ScrollByWheel(-3));
    }
}
