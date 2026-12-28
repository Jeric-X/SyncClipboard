using Moq;
using SyncClipboard.Core.ViewModels.Sub;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryMultiSelectionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ShiftClickExtendsFromOriginalAnchorAndTracksStarredRecordsOnlyOnce()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var rows = model.HistoryItems;
        model.SelectedItem = rows[4];
        model.HandleRecordClick(rows[4], ctrlPressed: true, shiftPressed: false);
        Assert.IsTrue(model.AreSelectedRecordsStarred);

        model.HandleRecordClick(rows[7], ctrlPressed: false, shiftPressed: true);
        model.HandleRecordClick(rows[2], ctrlPressed: false, shiftPressed: true);
        Assert.HasCount(6, model.VisibleSelectedItems);
        Assert.AreEqual(6, model.SelectedHistoryCount);
        Assert.AreEqual(1, model.SelectedStarredHistoryCount);
        Assert.IsFalse(model.AreSelectedRecordsStarred);
        Assert.IsTrue(rows.Skip(2).Take(6).All(row => row.IsSelected));

        model.ToggleRecordSelection(rows[4]);
        Assert.AreEqual(0, model.SelectedStarredHistoryCount);
        model.HandleRecordClick(rows[6], ctrlPressed: false, shiftPressed: true);
        Assert.AreEqual(6, model.SelectedHistoryCount);
        Assert.AreEqual(1, model.SelectedStarredHistoryCount);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task SelectAllPreservesOtherFiltersAndReattachesOnlyTheCurrentPage()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var outsideFilter = model.HistoryItems[1];
        model.EnterMultiSelect(outsideFilter);
        model.SelectedTags = ["Red"];
        await fixture.ReloadAsync();
        Assert.IsFalse(outsideFilter.IsSelected);
        Assert.IsEmpty(model.VisibleSelectedItems);

        await model.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(51, model.SelectedHistoryCount);
        Assert.AreEqual(25, model.SelectedStarredHistoryCount);
        Assert.AreEqual(50, model.SelectedInCurrentFilterCount);
        Assert.IsTrue(model.IsCurrentFilterFullySelected);
        Assert.HasCount(20, model.VisibleSelectedItems);
        await model.NotifyScrollPositionAsync(10, 10, 20);
        Assert.HasCount(40, model.VisibleSelectedItems);
        Assert.AreEqual(50, model.SelectedInCurrentFilterCount);

        await model.SetCurrentFilterSelectionAsync(false);
        Assert.AreEqual(1, model.SelectedHistoryCount);
        Assert.AreEqual(0, model.SelectedStarredHistoryCount);
        Assert.IsFalse(model.IsCurrentFilterFullySelected);
        Assert.IsEmpty(model.VisibleSelectedItems);
        model.SelectedTags = [];
        await fixture.ReloadAsync();
        var replacement = model.VisibleSelectedItems.Single();
        Assert.AreNotSame(outsideFilter, replacement);
        Assert.AreSame(model.HistoryItems[1], replacement);
        Assert.AreEqual(outsideFilter.Key, replacement.Key);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ExitDoesNotWaitForDatabaseOrLetPendingSelectAllRestoreSelections()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        model.EnterMultiSelect(model.HistoryItems[0]);
        await fixture.DatabaseLock.WaitAsync(token);
        var pending = model.SetCurrentFilterSelectionAsync(true);
        try
        {
            model.ExitMultiSelect();
            await model.RefreshSelectionSummaryAsync().WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.AreEqual(0, model.SelectedInCurrentFilterCount);
            Assert.IsFalse(model.IsCurrentFilterFullySelected);
        }
        finally
        {
            fixture.DatabaseLock.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.AreEqual(0, model.SelectedHistoryCount);
        Assert.IsEmpty(model.VisibleSelectedItems);
        Assert.IsFalse(model.HistoryItems.Any(row => row.IsSelected));
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task LateDatabaseSummaryCannotReplaceTransferCountsForTheSameSelection()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        model.EnterMultiSelect(model.HistoryItems[0]);
        await model.SetCurrentFilterSelectionAsync(true);

        fixture.SetFilterWithoutReload(HistoryFilterType.Image);
        await fixture.DatabaseLock.WaitAsync(token);
        var pending = model.RefreshSelectionSummaryAsync();
        try
        {
            fixture.SetFilterWithoutReload(HistoryFilterType.Transferring);
            await model.RefreshSelectionSummaryAsync().WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.AreEqual(model.HistoryItems.Count, model.SelectedInCurrentFilterCount);
        }
        finally
        {
            fixture.DatabaseLock.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.AreEqual(20, model.SelectedInCurrentFilterCount);
        Assert.IsTrue(model.IsCurrentFilterFullySelected);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task BatchDeleteUsesConfirmedTargetsAndKeepsLaterSelections()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var confirmed = model.HistoryItems[0];
        var later = model.HistoryItems[1];
        model.EnterMultiSelect(confirmed);
        fixture.ConfirmationDialog.Setup(dialog => dialog.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Callback(() => model.EnterMultiSelect(later)).ReturnsAsync(true);
        await model.ConfirmDeleteSelectedCommand.ExecuteAsync(null);

        Assert.IsTrue((await fixture.ReadStoredRecordAsync(confirmed)).IsDeleted);
        Assert.IsFalse((await fixture.ReadStoredRecordAsync(later)).IsDeleted);
        Assert.AreEqual(later.Key, model.GetTagEditSelection().Single());
        Assert.AreSame(later, model.VisibleSelectedItems.Single());
        fixture.Logger.VerifyNoOtherCalls();
    }
}
