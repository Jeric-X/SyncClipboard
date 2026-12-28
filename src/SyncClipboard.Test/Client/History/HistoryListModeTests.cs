using SyncClipboard.Core.Commons;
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
