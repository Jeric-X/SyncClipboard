using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryScaleShortcutTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ScaleFollowsMenuPresetsAndStopsAtBothEnds()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var model = fixture.ViewModel;
        var ctrl = new Hotkey(Key.Ctrl);
        fixture.Config.SetConfig(new HistoryShortcutConfig { Shortcuts = { [HistoryShortcutAction.QuickActionPrefix] = ctrl } });
        model.HandleKeyPress(Key.Ctrl, ctrl);
        model.UiScalePercent = 110;
        foreach (var expected in new[] { 125, 150, 175, 200, 200 })
        {
            Assert.IsTrue(model.HandleKeyPress(Key.Equal, ctrl));
            Assert.AreEqual(expected, model.UiScalePercent);
        }
        model.UiScalePercent = 60;
        Assert.IsTrue(model.HandleKeyPress(Key.Subtract, ctrl));
        Assert.IsTrue(model.HandleKeyPress(Key.Minus, ctrl));
        Assert.AreEqual(50, new ConfigBase(fixture.RuntimeConfig.Path).GetConfig<HistoryWindowConfig>().UiScalePercent);
    }

    [TestMethod]
    public async Task SettingsAllowWindowShortcutsOutsideTheShortcutRecorder()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var model = fixture.ViewModel;
        model.Filters.Categories.ShowSettingsCommand.Execute(null);
        var ctrl = new Hotkey(Key.Ctrl);
        var ctrlShift = new Hotkey(Key.Ctrl, Key.Shift);
        model.HandleKeyPress(Key.Ctrl, ctrl);
        Assert.IsFalse(model.HandleKeyPress(Key.P, ctrl));
        model.HandleKeyPress(Key.Shift, ctrlShift);
        Assert.IsTrue(model.HandleKeyPress(Key.Equal, ctrlShift));
        Assert.AreEqual(110, model.UiScalePercent);

        using (model.HoldForModalOperation())
        {
            Assert.IsFalse(model.HandleKeyPress(Key.Equal, ctrlShift));
            Assert.AreEqual(110, model.UiScalePercent);
            model.HandleKeyRelease(Key.Shift, ctrl);
            Assert.IsFalse(model.HandleKeyPress(Key.W, ctrl));
        }
        Assert.IsTrue(model.HandleKeyPress(Key.W, ctrl));
        fixture.Window.Verify(window => window.Hide(), Times.Once);
    }
}
