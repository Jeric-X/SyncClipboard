using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels.Sub;
using System.Text.Json;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryListModeTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(HistoryListMode.MultiLine, false, false)]
    [DataRow(HistoryListMode.SingleLine, true, true)]
    [DataRow(HistoryListMode.SingleLineWhenPreview, false, true)]
    public async Task PreviewTogglesRespectListModeAndImageGallery(HistoryListMode mode, bool closed, bool open)
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var model = fixture.ViewModel;
        fixture.SetFilterWithoutReload(HistoryFilterType.Image);
        model.ListMode = mode;
        Assert.AreEqual(closed, model.IsCompactListMode);
        Assert.AreEqual(!closed, model.ShowImageGallery);

        model.ShowPreviewPanel = true;
        Assert.AreEqual(open, model.IsCompactListMode);
        Assert.AreEqual(!open, model.ShowImageGallery);

        model.ShowPreviewPanel = false;
        Assert.AreEqual(closed, model.IsCompactListMode);
        Assert.AreEqual(!closed, model.ShowImageGallery);
        Assert.AreEqual(mode, new ConfigBase(fixture.RuntimeConfig.Path).GetConfig<HistoryWindowConfig>().ListMode);
    }

    [TestMethod]
    public async Task GalleryNavigationKeepsTheColumnAndHandlesAPartialLastRow()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadGalleryAsync(10);
        fixture.Window.SetupGet(window => window.GalleryColumnCount).Returns(4);
        var model = fixture.ViewModel;
        var selection = model.Selection;
        selection.SelectedItem = null;
        Assert.IsTrue(model.HandleKeyPress(Key.Down));
        Assert.AreEqual(0, selection.SelectedIndex);
        selection.SelectedIndex = 2;
        Assert.IsTrue(model.HandleKeyPress(Key.Up));
        Assert.AreEqual(2, selection.SelectedIndex);
        selection.SelectedIndex = 8;
        Assert.IsTrue(model.HandleKeyPress(Key.Down));
        Assert.AreEqual(8, selection.SelectedIndex);
        selection.SelectedIndex = 7;
        Assert.IsTrue(model.HandleKeyPress(Key.Down));
        Assert.AreEqual(9, selection.SelectedIndex);
        Assert.IsTrue(model.HandleKeyPress(Key.Right));
        Assert.AreEqual(9, selection.SelectedIndex);
        Assert.IsTrue(model.HandleKeyPress(Key.Up));
        Assert.AreEqual(5, selection.SelectedIndex);
    }

    [TestMethod]
    public async Task GalleryArrowsRespectShortcutsMultiSelectAndCompactListMode()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadGalleryAsync(10);
        fixture.Window.SetupGet(window => window.GalleryColumnCount).Returns(4);
        var model = fixture.ViewModel;
        model.Selection.SelectedIndex = 2;
        fixture.Config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = { [HistoryShortcutAction.FirstItem] = new(Key.Left), [HistoryShortcutAction.PreviousItem] = new(Key.F3) }
        });
        Assert.IsTrue(model.HandleKeyPress(Key.F3));
        Assert.AreEqual(1, model.Selection.SelectedIndex);
        Assert.IsTrue(model.HandleKeyPress(Key.Left));
        Assert.AreEqual(0, model.Selection.SelectedIndex);

        model.Selection.EnterMultiSelect(fixture.Records[0]);
        model.HandleKeyPress(Key.Right);
        model.HandleKeyPress(Key.Down);
        Assert.AreEqual(0, model.Selection.SelectedIndex);
        Assert.AreSame(fixture.Records[0], model.Selection.VisibleSelectedItems.Single());
        model.Selection.ExitMultiSelect();

        model.ListMode = HistoryListMode.SingleLine;
        Assert.IsFalse(model.HandleKeyPress(Key.Right));
        Assert.IsTrue(model.HandleKeyPress(Key.Down));
        Assert.AreEqual(1, model.Selection.SelectedIndex);
    }

    [TestMethod]
    [DataRow("{}", HistoryListMode.SingleLineWhenPreview)]
    [DataRow("""{"CompactListWhenPreview":true}""", HistoryListMode.SingleLineWhenPreview)]
    [DataRow("""{"CompactListWhenPreview":false}""", HistoryListMode.MultiLine)]
    [DataRow("""{"CompactListWhenPreview":false,"ListMode":1}""", HistoryListMode.SingleLine)]
    [DataRow("""{"ListMode":1,"CompactListWhenPreview":true}""", HistoryListMode.SingleLine)]
    public void WindowSettingsMigrateToOneListMode(string json, HistoryListMode expected)
    {
        var config = JsonSerializer.Deserialize<HistoryWindowConfig>(json)!;
        Assert.AreEqual(expected, config.ListMode);

        var saved = JsonSerializer.SerializeToElement(config);
        Assert.AreEqual(expected, saved.GetProperty(nameof(config.ListMode)).Deserialize<HistoryListMode>());
        Assert.IsFalse(saved.TryGetProperty("CompactListWhenPreview", out _));
    }
}
