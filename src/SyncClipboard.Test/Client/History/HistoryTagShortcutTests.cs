using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryTagShortcutTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task EditShortcut_UsesConfiguredKeyAndOnlyOpensForASingleCurrentRecord()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        using var services = new ConfigurationTestServices();
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}");
            var config = new ConfigManager(path, services.Upgrader);
            config.SetConfig(new HistoryShortcutConfig { Shortcuts = { [HistoryShortcutAction.QuickActionPrefix] = Hotkey.Nothing } });
            var window = new Mock<IHistoryWindow>();
            var model = fixture.ViewModel;
            Fixture.SetField(model, "_configManager", config);
            Fixture.SetField(model, "window", window.Object);
            model.SelectedItem = fixture.Records[0];
            model.HandleKeyPress(Key.Ctrl, isCtrlPressed: true);
            Assert.IsTrue(model.HandleKeyPress(Key.T, isCtrlPressed: true));
            window.Verify(value => value.ShowTagPicker(), Times.Once);
            window.Invocations.Clear();

            using (model.HoldForModalOperation())
            {
                var selected = model.SelectedItem;
                Assert.IsFalse(model.HandleKeyPress(Key.Ctrl, isCtrlPressed: true));
                Assert.IsFalse(model.HandleKeyPress(Key.T, isCtrlPressed: true));
                Assert.IsFalse(model.HandleKeyPress(Key.Down));
                Assert.IsFalse(model.HandleKeyPress(Key.Enter));
                Assert.IsFalse(model.HandleKeyPress(Key.Esc));
                Assert.AreSame(selected, model.SelectedItem);
            }
            var ctrl = new Hotkey(Key.Ctrl);
            Assert.IsFalse(model.HandleKeyPress(Key.T, ctrl));
            Assert.IsFalse(model.HandleKeyPress(Key.Enter, new Hotkey(Key.Alt)));
            window.VerifyNoOtherCalls();
            model.HandleKeyRelease(Key.Ctrl, Hotkey.Nothing);
            model.HandleKeyPress(Key.Ctrl, ctrl);
            Assert.IsTrue(model.HandleKeyPress(Key.T, ctrl));
            window.Verify(value => value.ShowTagPicker(), Times.Once);
            window.Invocations.Clear();

            model.HandleKeyRelease(Key.Ctrl, ctrl);
            Assert.IsFalse(model.HandleKeyPress(Key.T, ctrl));
            model.HandleKeyPress(Key.Ctrl, ctrl);
            model.IsMultiSelecting = true;
            model.HandleKeyPress(Key.T, isCtrlPressed: true);
            model.IsMultiSelecting = false;
            fixture.SetFilterWithoutReload(HistoryFilterType.Transferring);
            model.HandleKeyPress(Key.T, isCtrlPressed: true);
            fixture.SetFilterWithoutReload(HistoryFilterType.All);
            model.SelectedItem = null;
            model.HandleKeyPress(Key.T, isCtrlPressed: true);
            window.VerifyNoOtherCalls();

            var shortcuts = config.GetConfig<HistoryShortcutConfig>();
            config.SetConfig(shortcuts with { Shortcuts = new(shortcuts.Shortcuts) { [HistoryShortcutAction.EditTags] = new(Key.F2) } });
            model.SelectedItem = fixture.Records[0];
            Assert.IsFalse(model.HandleKeyPress(Key.T, isCtrlPressed: true));
            Assert.IsTrue(model.HandleKeyPress(Key.F2));
            window.Verify(value => value.ShowTagPicker(), Times.Once);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Navigation_UsesFirstSelectedColumnAndWrapsThroughAllTags()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        var model = fixture.ViewModel;
        await model.RefreshTagOptionsAsync();
        var tags = model.TagOptions.ToArray();
        Assert.HasCount(4, tags);
        var layout = new HistoryTagLayout();
        layout.Begin(0, 200, 30, 40);
        layout.Add(tags[0], 0, 0, 70, 30);
        layout.Add(tags[1], 80, 0, 70, 30);
        layout.Add(tags[2], 0, 40, 70, 70);
        layout.Add(tags[3], 80, 40, 70, 70);
        model.SelectedTags = [tags[2].Name!, tags[1].Name!];
        await fixture.ReloadAsync();

        Assert.AreEqual(40d, model.NavigateTag(layout, forward: true, vertical: true));
        Assert.AreEqual(tags[3].Name, model.SelectedTags.Single());
        await fixture.ReloadAsync();
        model.NavigateTag(layout, forward: true, vertical: false);
        Assert.IsEmpty(model.SelectedTags);
        await fixture.ReloadAsync();
        model.NavigateTag(layout, forward: false, vertical: false);
        Assert.AreEqual(tags[3].Name, model.SelectedTags.Single());
        await fixture.ReloadAsync();
    }

    [TestMethod]
    public async Task EmptyCandidates_PreserveCurrentFilter()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.ViewModel.RefreshTagOptionsAsync();
        var model = fixture.ViewModel;
        model.SelectedTags = ["Red"];
        Assert.IsNull(model.NavigateTag(new HistoryTagLayout(), forward: true, vertical: false));
        Assert.AreEqual("Red", model.SelectedTags.Single());
        await fixture.ReloadAsync();
    }

    [TestMethod]
    public async Task HiddenBarAndModalOperation_DoNotConsumeTagShortcuts()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        using var services = new ConfigurationTestServices();
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}");
            var config = new ConfigManager(path, services.Upgrader);
            config.SetConfig(new HistoryShortcutConfig { Shortcuts = { [HistoryShortcutAction.QuickActionPrefix] = Hotkey.Nothing } });
            var window = new Mock<IHistoryWindow>();
            var model = fixture.ViewModel;
            Fixture.SetField(model, "_configManager", config);
            Fixture.SetField(model, "window", window.Object);
            model.HandleKeyPress(Key.Ctrl, isCtrlPressed: true);
            await model.RefreshTagOptionsAsync();
            Assert.IsFalse(model.HandleKeyPress(Key.Right, isCtrlPressed: true));
            window.VerifyNoOtherCalls();

            await model.SetPinnedTagsAsync(["Work"]);
            Assert.IsTrue(model.HandleKeyPress(Key.Right, isCtrlPressed: true));
            window.Verify(value => value.NavigateTagFilter(true), Times.Once);
            window.Invocations.Clear();

            fixture.RuntimeConfig.SetConfig(new HistoryWindowConfig { ShowTagBar = false });
            Assert.IsFalse(model.HandleKeyPress(Key.Right, isCtrlPressed: true));
            fixture.RuntimeConfig.SetConfig(new HistoryWindowConfig());
            fixture.SetFilterWithoutReload(HistoryFilterType.Transferring);
            Assert.IsFalse(model.HandleKeyPress(Key.Right, isCtrlPressed: true));
            fixture.SetFilterWithoutReload(HistoryFilterType.All);
            using var modal = model.HoldForModalOperation();
            Assert.IsFalse(model.HandleKeyPress(Key.Right, isCtrlPressed: true));
            window.VerifyNoOtherCalls();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
