using Moq;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels.Sub;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryTitleShortcutTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task EditShortcut_UsesConfiguredKeyAndOnlyOpensForASingleCurrentRecord()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var config = fixture.Config;
        var window = fixture.Window;
        window.Invocations.Clear();
        var model = fixture.ViewModel;
        model.Selection.SelectedItem = fixture.Records[0];
        Assert.IsTrue(model.HandleKeyPress(Key.F2));
        window.Verify(value => value.ShowTitleEditor(), Times.Once);
        window.Invocations.Clear();

        using (model.HoldForModalOperation())
        {
            var selected = model.Selection.SelectedItem;
            Assert.IsFalse(model.HandleKeyPress(Key.F2));
            Assert.IsFalse(model.HandleKeyPress(Key.Down));
            Assert.IsFalse(model.HandleKeyPress(Key.Enter));
            Assert.IsFalse(model.HandleKeyPress(Key.Esc));
            Assert.AreSame(selected, model.Selection.SelectedItem);
        }
        model.Selection.IsMultiSelecting = true;
        model.HandleKeyPress(Key.F2);
        model.Selection.IsMultiSelecting = false;
        fixture.SetFilterWithoutReload(HistoryFilterType.Transferring);
        model.HandleKeyPress(Key.F2);
        fixture.SetFilterWithoutReload(HistoryFilterType.All);
        model.Selection.SelectedItem = null;
        model.HandleKeyPress(Key.F2);
        window.VerifyNoOtherCalls();

        config.SetConfig(new HistoryShortcutConfig { Shortcuts = { [HistoryShortcutAction.EditTitle] = new(Key.F3) } });
        model.Selection.SelectedItem = fixture.Records[0];
        Assert.IsFalse(model.HandleKeyPress(Key.F2));
        Assert.IsTrue(model.HandleKeyPress(Key.F3));
        window.Verify(value => value.ShowTitleEditor(), Times.Once);
        window.Invocations.Clear();

        config.SetConfig(new HistoryShortcutConfig { Shortcuts = { [HistoryShortcutAction.EditTitle] = Hotkey.Nothing } });
        Assert.IsFalse(model.HandleKeyPress(Key.F2));
        Assert.IsFalse(model.HandleKeyPress(Key.F3));
        window.VerifyNoOtherCalls();
    }
}
