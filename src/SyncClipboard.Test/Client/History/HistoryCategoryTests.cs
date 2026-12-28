using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Shared.Profiles;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryCategoryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("A01", "A0")]
    [DataRow("sync", "SY")]
    [DataRow("123", "12")]
    [DataRow("7x", "7X")]
    [DataRow("1", "1")]
    [DataRow("中文", "中")]
    [DataRow("a类", "A")]
    [DataRow("👩‍💻工作", "👩‍💻")]
    [DataRow("A1️⃣", "A")]
    public void SidebarInitialsUseTwoAsciiLettersOrDigitsOrOneWholeCharacter(string name, string expected)
    {
        var option = new HistoryCategoryOption(HistoryFilterType.Custom, name, "");
        Assert.AreEqual(expected, option.Initials);
    }

    [TestMethod]
    public async Task HiddenCategoriesKeepRulesAndSlotsAndAreSkippedDuringNavigation()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var categories = new HistoryCategoriesViewModel(fixture.RuntimeConfig, () => { });
        var editor = categories.CreateEditor(null, ["Work"], ["Work"]);
        editor.Name = "Bookmarks";
        categories.Save(editor);
        var rows = categories.CreateRows();
        rows.Move(rows.Count - 1, 1);
        categories.SaveLayout(rows, true);
        rows[1].IsShown = false;
        rows[0].IsShown = false;
        categories.SaveLayout(rows, false);
        Assert.AreEqual(HistoryFilterType.Text, categories.Selected.Kind);
        categories.Navigate(-1);
        Assert.AreEqual(HistoryFilterType.File, categories.Selected.Kind);
        categories.Options.Move(0, 1);
        categories.SaveOrder();

        var reopened = new HistoryCategoriesViewModel(new ConfigBase(fixture.RuntimeConfig.Path), () => { });
        Assert.IsFalse(reopened.ShowTransfersButton);
        Assert.AreEqual(HistoryFilterType.Link, reopened.Selected.Kind);
        rows = reopened.CreateRows();
        Assert.IsFalse(rows[1].IsShown);
        var edit = reopened.CreateEditor(rows[1].Option.Custom, [], []);
        Assert.IsTrue(edit.Tags.Single().Selected);
        edit.Name = "Work links";
        reopened.Save(edit);
        Assert.IsFalse(reopened.Options.Any(item => item.IsCustom));
        rows = reopened.CreateRows();
        foreach (var row in rows)
            row.IsShown = false;
        reopened.SaveLayout(rows, true);
        Assert.AreEqual(HistoryFilterType.All, reopened.Options.Single().Kind);
        Assert.IsTrue(reopened.ShowTransfersButton);
        rows[1].IsShown = true;
        reopened.SaveLayout(rows, true);
        Assert.AreEqual("Work links", reopened.Options.Single().Name);
        Assert.AreEqual(reopened.Options.Single(), reopened.Selected);
    }

    [TestMethod]
    public async Task LinksUseWholeTextBeforePagingAndCombineWithTagsAndOtherTypes()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.SetRecordTextAsync(i => (i % 5) switch
        {
            0 => $"  HTTPS://example.org/{i}?a=1#part\n",
            1 => $"http://example.org/{i}",
            2 => $"see https://example.org/{i}",
            3 => $"https://example.org/{i} note",
            _ => $"file:///folder/{i}"
        });
        var model = fixture.ViewModel;
        fixture.SetFilterWithoutReload(HistoryFilterType.Link);
        await fixture.LoadAsync();
        Assert.HasCount(20, fixture.Records);
        await model.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(40, model.SelectedHistoryCount);
        var editor = model.Categories.CreateEditor(null, ["Red"], ["Red"]);
        Assert.IsTrue(editor.Link);
        Assert.IsFalse(editor.Text);
        editor.Name = "Reference";
        editor.Image = true;
        model.Categories.Save(editor);
        await fixture.ReloadAsync();
        Assert.IsFalse(model.ShowImageGallery);
        Assert.HasCount(20, fixture.Records);
        Assert.IsTrue(fixture.Records.All(record => int.Parse(record.Hash) % 10 is 0 or 6));
        await fixture.ChangeStoredTagsAsync(1, ["Red"]);
        Assert.IsTrue(fixture.Records.Any(record => int.Parse(record.Hash) == 1));
        await fixture.ChangeStoredTagsAsync(3, ["Red"]);
        Assert.IsFalse(fixture.Records.Any(record => int.Parse(record.Hash) == 3));
        model.SelectedFilter = HistoryFilterType.Text;
        await fixture.ReloadAsync();
        Assert.IsTrue(fixture.Records.Any(record => int.Parse(record.Hash) == 0));
        Assert.IsTrue(fixture.Records.Any(record => int.Parse(record.Hash) == 3));
    }

    [TestMethod]
    public async Task SidebarOrderSurvivesRenameReopenAndTemporarilyHidingStarred()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var config = fixture.RuntimeConfig;
        config.SetConfig(new HistoryWindowConfig { ShowStarredFilter = true });
        var categories = new HistoryCategoriesViewModel(config, () => { });
        var editor = categories.CreateEditor(null, [], []);
        editor.Name = "Project";
        categories.Save(editor);
        var options = categories.Options;
        options.Move(options.IndexOf(categories.Selected), 0);
        options.Move(options.IndexOf(options.Single(item => item.Kind == HistoryFilterType.Starred)), 1);
        categories.SaveOrder();
        config.SetConfig(config.GetConfig<HistoryWindowConfig>() with { ShowStarredFilter = false });
        categories.Refresh();
        categories.Options.Move(2, 1);
        categories.SaveOrder();
        editor = categories.CreateEditor(categories.Selected.Custom, [], []);
        editor.Name = "Renamed";
        categories.Save(editor);
        config.SetConfig(config.GetConfig<HistoryWindowConfig>() with { ShowStarredFilter = true });

        var reopened = new HistoryCategoriesViewModel(new ConfigBase(config.Path), () => { });
        Assert.AreEqual("Renamed", reopened.Options[0].Name);
        Assert.AreEqual(HistoryFilterType.Starred, reopened.Options[1].Kind);
        Assert.AreEqual(HistoryFilterType.Text, reopened.Options[2].Kind);
        Assert.AreEqual(HistoryFilterType.All, reopened.Selected.Kind);
        reopened.Navigate(-1);
        Assert.AreEqual(HistoryFilterType.Text, reopened.Selected.Kind);
        reopened.Selected = reopened.Options[0];
        reopened.Delete(reopened.Selected.Custom!);
        Assert.AreEqual(HistoryFilterType.All, reopened.Selected.Kind);
        Assert.AreEqual(HistoryFilterType.Starred, reopened.Options[0].Kind);
    }

    [TestMethod]
    public async Task ImageCategorySurvivesReopenAndEditingPreservesItsPosition()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var categories = new HistoryCategoriesViewModel(fixture.RuntimeConfig, () => { });
        categories.SelectBuiltIn(HistoryFilterType.Image);
        var editor = categories.CreateEditor(null, ["Work"], ["Work"]);
        editor.Name = "  Screenshots  ";
        categories.Save(editor);

        var reopened = new HistoryCategoriesViewModel(new ConfigBase(fixture.RuntimeConfig.Path), () => { });
        reopened.Navigate(-1);
        Assert.IsTrue(reopened.IsImageOnly);
        Assert.AreEqual("Screenshots", reopened.Selected.Name);
        var edit = reopened.CreateEditor(reopened.Selected.Custom, [], []);
        Assert.IsTrue(edit.Tags.Single().Selected);
        edit.Text = true;
        edit.Name = "Project";
        reopened.Save(edit);
        Assert.IsFalse(reopened.IsImageOnly);
        Assert.AreEqual(ProfileTypeFilter.Image | ProfileTypeFilter.Text, reopened.Selected.Types);
        Assert.HasCount(1, reopened.Options.Where(option => option.Custom is not null));
        reopened.Navigate(1);
        Assert.AreEqual(HistoryFilterType.All, reopened.Selected.Kind);
        reopened.Navigate(-1);
        reopened.Delete(reopened.Selected.Custom!);
        Assert.AreEqual(HistoryFilterType.All, reopened.Selected.Kind);
        Assert.IsEmpty(reopened.Options.Where(option => option.Custom is not null));
    }

    [TestMethod]
    [DataRow(false, 67)]
    [DataRow(true, 17)]
    public async Task TagRulesApplyBeforePagingToLiveChangesAndToSelectAll(bool matchAll, int expected)
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        var model = fixture.ViewModel;
        var editor = model.Categories.CreateEditor(null, ["Red", "Blue"], ["Red", "Blue"]);
        editor.Name = "Tagged";
        editor.MatchAllTags = matchAll;
        model.Categories.Save(editor);
        await fixture.ReloadAsync();
        Assert.HasCount(Math.Min(20, expected), fixture.Records);
        await model.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(expected, model.SelectedHistoryCount);
        await fixture.ChangeStoredTagsAsync(1, ["Red", "Blue"]);
        Assert.IsTrue(fixture.Records.Any(record => record.Text == "record 1"));
        await fixture.ChangeStoredTagsAsync(1, ["red"]);
        Assert.IsFalse(fixture.Records.Any(record => record.Text == "record 1"));

        model.SelectedTags = ["Blue"];
        await fixture.ReloadAsync();
        await fixture.RefreshCountsAsync();
        Assert.AreEqual(matchAll ? 17 : 34, model.SelectedInCurrentFilterCount);
        Assert.IsTrue(fixture.Records.All(record => record.Tags!.Contains("Blue")));
    }

    [TestMethod]
    public async Task DuplicateOrEmptyCategoryCannotReplaceExistingRule()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var categories = new HistoryCategoriesViewModel(fixture.RuntimeConfig, () => { });
        var editor = categories.CreateEditor(null, [], []);
        Assert.ThrowsExactly<ArgumentException>(() => categories.Save(editor));
        editor.Name = "Projects";
        categories.Save(editor);
        var duplicate = categories.CreateEditor(null, [], []);
        duplicate.Name = " projects ";
        Assert.ThrowsExactly<ArgumentException>(() => categories.Save(duplicate));
        Assert.AreEqual("Projects", categories.Selected.Name);
    }
}
