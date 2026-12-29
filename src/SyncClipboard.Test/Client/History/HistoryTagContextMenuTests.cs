using SyncClipboard.Core.ViewModels;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryTagContextMenuTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task RenameAndDelete_UpdateAllKnownRecordsPinsAndFilters()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        var model = fixture.ViewModel;
        await model.Filters.RefreshTagOptionsAsync();
        await model.Filters.SetPinnedTagsAsync(["Red", "empty"]);
        model.Filters.SelectedTags = ["Red"];
        await fixture.ReloadAsync();

        Assert.IsTrue(await model.Filters.RenameTagAsync("Red", "Renamed", false));
        await fixture.ReloadAsync();
        AssertNames(model.Filters.PinnedTags, "Renamed", "empty");
        AssertNames(model.Filters.SelectedTags, "Renamed");
        Assert.AreEqual(50, model.Filters.TagOptions.Single(tag => tag.Name == "Renamed").Count);
        Assert.IsFalse(model.Filters.TagOptions.Any(tag => tag.Name == "Red"));

        await model.Filters.DeleteTagAsync("Renamed");
        await fixture.ReloadAsync();
        AssertNames(model.Filters.PinnedTags, "empty");
        Assert.IsEmpty(model.Filters.SelectedTags);
        Assert.IsTrue(model.Filters.TagOptions.Single(tag => tag.Name is null).IsSelected);
        Assert.IsFalse((await fixture.Manager.GetTagCountsAsync(TestContext.CancellationTokenSource.Token)).ContainsKey("Renamed"));
        Assert.IsFalse(model.Filters.TagOptions.Any(tag => tag.Name == "Renamed"));
        Assert.IsNotEmpty(fixture.Records);
    }

    [TestMethod]
    public async Task MergeIntoEmptyPin_RequiresConfirmationAndPreservesDestinationPosition()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var model = fixture.ViewModel;
        await model.Filters.SetPinnedTagsAsync(["source", "middle", "target"]);
        model.Filters.MultiTagFilter = true;
        model.Filters.SelectedTags = ["source", "target"];
        await fixture.ReloadAsync();
        Assert.IsFalse(await model.Filters.RenameTagAsync("source", "target", false));
        AssertNames(model.Filters.PinnedTags, "source", "middle", "target");
        Assert.IsTrue(await model.Filters.RenameTagAsync("source", "target", true));
        await fixture.ReloadAsync();
        AssertNames(model.Filters.PinnedTags, "middle", "target");
        AssertNames(model.Filters.SelectedTags, "target");
        await model.Filters.DeleteTagAsync("target");
        await fixture.ReloadAsync();
        AssertNames(model.Filters.PinnedTags, "middle");
        Assert.IsEmpty(model.Filters.SelectedTags);
        Assert.IsFalse(model.Filters.TagOptions.Any(tag => tag.Name == "source" || tag.Name == "target"));
    }

    [TestMethod]
    public async Task RenameDialog_RequiresSeparateConfirmationForEachConflictingName()
    {
        var writes = new List<string>();
        var model = new HistoryTagRenameViewModel("old", (name, merge) =>
        {
            if (merge)
                writes.Add(name);
            return Task.FromResult(merge);
        })
        {
            NewName = "existing"
        };
        Assert.IsFalse(await model.SaveAsync());
        Assert.IsNotEmpty(model.Message);
        Assert.IsEmpty(writes);
        model.NewName = "another";
        Assert.IsEmpty(model.Message);
        Assert.IsFalse(await model.SaveAsync());
        Assert.IsEmpty(writes);
        Assert.IsTrue(await model.SaveAsync());
        AssertNames(writes, "another");
    }

    [TestMethod]
    public async Task RenameDialog_InvalidInputAndSaveFailureKeepEditorOpenForRetry()
    {
        var attempts = 0;
        var model = new HistoryTagRenameViewModel("old", (_, _) =>
        {
            attempts++;
            return attempts == 1 ? throw new IOException("save failed") : Task.FromResult(true);
        })
        {
            NewName = "\n"
        };
        Assert.IsFalse(await model.SaveAsync());
        Assert.AreEqual(0, attempts);
        model.NewName = "new";
        Assert.IsFalse(await model.SaveAsync());
        Assert.AreEqual("save failed", model.Message);
        Assert.IsTrue(await model.SaveAsync());
        Assert.AreEqual(2, attempts);
    }
    private static void AssertNames(IEnumerable<string> actual, params string[] expected) =>
        CollectionAssert.AreEqual(expected, actual.ToArray());
}
