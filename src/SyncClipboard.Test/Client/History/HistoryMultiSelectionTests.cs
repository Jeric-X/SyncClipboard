using Moq;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Shared.Profiles;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryMultiSelectionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ContextMenuSelectsTheCurrentRowAndIgnoresDeletedTargets()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var selection = fixture.ViewModel.Selection;
        var original = fixture.Records[0];
        await fixture.ReloadAsync();
        Assert.AreNotSame(original, fixture.Records[0]);

        selection.EnterMultiSelectCommand.Execute(original);
        Assert.AreSame(fixture.Records[0], selection.VisibleSelectedItems.Single());
        selection.ExitMultiSelect();
        fixture.ViewModel.Browser.OnHistoryRemoved(original.ToHistoryRecord());
        selection.EnterMultiSelectCommand.Execute(original);
        Assert.IsFalse(selection.IsMultiSelecting);
        Assert.IsEmpty(selection.VisibleSelectedItems);
    }

    [TestMethod]
    public async Task ShiftClickExtendsFromOriginalAnchorAndTracksStarredRecordsOnlyOnce()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var rows = model.Browser.HistoryItems;
        model.Selection.SelectedItem = rows[4];
        model.Selection.HandleRecordClick(rows[4], ctrlPressed: true, shiftPressed: false);
        Assert.IsTrue(model.Selection.AreSelectedRecordsStarred);

        model.Selection.HandleRecordClick(rows[7], ctrlPressed: false, shiftPressed: true);
        model.Selection.HandleRecordClick(rows[2], ctrlPressed: false, shiftPressed: true);
        Assert.HasCount(6, model.Selection.VisibleSelectedItems);
        Assert.AreEqual(6, model.Selection.SelectedHistoryCount);
        Assert.AreEqual(1, model.Selection.SelectedStarredHistoryCount);
        Assert.IsFalse(model.Selection.AreSelectedRecordsStarred);
        Assert.IsTrue(rows.Skip(2).Take(6).All(row => row.IsSelected));

        model.Selection.ToggleRecordSelection(rows[4]);
        Assert.AreEqual(0, model.Selection.SelectedStarredHistoryCount);
        model.Selection.HandleRecordClick(rows[6], ctrlPressed: false, shiftPressed: true);
        Assert.AreEqual(6, model.Selection.SelectedHistoryCount);
        Assert.AreEqual(1, model.Selection.SelectedStarredHistoryCount);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task SelectAllPreservesOtherFiltersAndReattachesOnlyTheCurrentPage()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var outsideFilter = model.Browser.HistoryItems[1];
        model.Selection.EnterMultiSelect(outsideFilter);
        model.Filters.SelectedTags = ["Red"];
        await fixture.ReloadAsync();
        Assert.IsFalse(outsideFilter.IsSelected);
        Assert.IsEmpty(model.Selection.VisibleSelectedItems);

        await model.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(51, model.Selection.SelectedHistoryCount);
        Assert.AreEqual(25, model.Selection.SelectedStarredHistoryCount);
        Assert.AreEqual(50, model.Selection.SelectedInCurrentFilterCount);
        Assert.IsTrue(model.Selection.IsCurrentFilterFullySelected);
        Assert.HasCount(20, model.Selection.VisibleSelectedItems);
        await model.Browser.NotifyScrollPositionAsync(10, 10, 20);
        Assert.HasCount(40, model.Selection.VisibleSelectedItems);
        Assert.AreEqual(50, model.Selection.SelectedInCurrentFilterCount);

        await model.Selection.SetCurrentFilterSelectionAsync(false);
        Assert.AreEqual(1, model.Selection.SelectedHistoryCount);
        Assert.AreEqual(0, model.Selection.SelectedStarredHistoryCount);
        Assert.IsFalse(model.Selection.IsCurrentFilterFullySelected);
        Assert.IsEmpty(model.Selection.VisibleSelectedItems);
        model.Filters.SelectedTags = [];
        await fixture.ReloadAsync();
        var replacement = model.Selection.VisibleSelectedItems.Single();
        Assert.AreNotSame(outsideFilter, replacement);
        Assert.AreSame(model.Browser.HistoryItems[1], replacement);
        Assert.AreEqual(outsideFilter.Key, replacement.Key);
        fixture.Logger.VerifyNoOtherCalls();
    }

    private async Task InterleaveWithSelectAllAsync(Fixture fixture, Action whilePending)
    {
        var token = TestContext.CancellationTokenSource.Token;
        var selection = fixture.ViewModel.Selection;
        selection.EnterMultiSelect(fixture.Records[0]);
        await fixture.DatabaseLock.WaitAsync(token);
        var pending = selection.SetCurrentFilterSelectionAsync(true);
        try
        {
            whilePending();
        }
        finally
        {
            fixture.DatabaseLock.Release();
        }
        await pending.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [TestMethod]
    public async Task UnrelatedDeletionDoesNotCancelSelectAll()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        fixture.SetFilterWithoutReload(HistoryFilterType.Text);
        await fixture.LoadAsync();
        var image = new HistoryRecord { Type = ProfileType.Image, Hash = new string('F', 64) };
        await InterleaveWithSelectAllAsync(fixture, () => fixture.ViewModel.Browser.OnHistoryRemoved(image));

        Assert.AreEqual(100, fixture.ViewModel.Selection.SelectedHistoryCount);
        Assert.IsTrue(fixture.ViewModel.Selection.IsCurrentFilterFullySelected);
    }

    [TestMethod]
    public async Task LateSelectAllKeepsLiveDeletionsAndStarChanges()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var removed = fixture.Records[1];
        var updated = fixture.Records[2].ToHistoryRecord();
        updated.Stared = true;
        await InterleaveWithSelectAllAsync(fixture, () =>
        {
            // Keep SQLite at its old snapshot to simulate a result arriving after the UI received newer events.
            fixture.ViewModel.Browser.OnHistoryRemoved(removed.ToHistoryRecord());
            fixture.Publish(new HistoryRecordVM(updated));
        });

        var selection = fixture.ViewModel.Selection;
        Assert.AreEqual(99, selection.SelectedHistoryCount);
        Assert.AreEqual(1, selection.SelectedStarredHistoryCount);
        CollectionAssert.DoesNotContain(selection.GetTagEditSelection(), removed.Key);
    }

    [TestMethod]
    public async Task ManualSelectionSupersedesPendingSelectAll()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var selection = fixture.ViewModel.Selection;
        await InterleaveWithSelectAllAsync(fixture, () => selection.ToggleRecordSelection(fixture.Records[1]));

        CollectionAssert.AreEquivalent(new[] { fixture.Records[0].Key, fixture.Records[1].Key }, selection.GetTagEditSelection());
    }

    [TestMethod]
    public async Task ExitDoesNotWaitForDatabaseOrLetPendingSelectAllRestoreSelections()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        model.Selection.EnterMultiSelect(model.Browser.HistoryItems[0]);
        await fixture.DatabaseLock.WaitAsync(token);
        var pending = model.Selection.SetCurrentFilterSelectionAsync(true);
        try
        {
            model.Selection.ExitMultiSelect();
            await model.Selection.RefreshSelectionSummaryAsync().WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.AreEqual(0, model.Selection.SelectedInCurrentFilterCount);
            Assert.IsFalse(model.Selection.IsCurrentFilterFullySelected);
        }
        finally
        {
            fixture.DatabaseLock.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.AreEqual(0, model.Selection.SelectedHistoryCount);
        Assert.IsEmpty(model.Selection.VisibleSelectedItems);
        Assert.IsFalse(model.Browser.HistoryItems.Any(row => row.IsSelected));
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task LateDatabaseSummaryCannotReplaceTransferCountsForTheSameSelection()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        var queue = fixture.PauseTransfers();
        await queue.EnqueueUpload(new TextProfile("upload"), ct: token);
        fixture.Logger.Invocations.Clear();
        fixture.SetFilterWithoutReload(HistoryFilterType.Transferring);
        await fixture.ReloadAsync();
        var model = fixture.ViewModel;
        model.Selection.EnterMultiSelect(fixture.Records.Single());

        fixture.SetFilterWithoutReload(HistoryFilterType.Image);
        await fixture.DatabaseLock.WaitAsync(token);
        var pending = model.Selection.RefreshSelectionSummaryAsync();
        try
        {
            fixture.SetFilterWithoutReload(HistoryFilterType.Transferring);
            await model.Selection.RefreshSelectionSummaryAsync().WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.AreEqual(model.Browser.HistoryItems.Count, model.Selection.SelectedInCurrentFilterCount);
        }
        finally
        {
            fixture.DatabaseLock.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.AreEqual(1, model.Selection.SelectedInCurrentFilterCount);
        Assert.IsTrue(model.Selection.IsCurrentFilterFullySelected);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task BatchStarTracksSelectedRecordsBeyondTheLoadedPage()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        fixture.ObserveHistoryUpdates();
        await fixture.LoadAsync();
        var selection = fixture.ViewModel.Selection;
        selection.EnterMultiSelect(fixture.Records[0]);
        await selection.SetCurrentFilterSelectionAsync(true);
        await selection.ConfirmToggleSelectedStarredCommand.ExecuteAsync(null);
        await fixture.RefreshCountsAsync();

        Assert.AreEqual(100, selection.SelectedStarredHistoryCount);
        Assert.IsTrue(selection.AreSelectedRecordsStarred);
        Assert.HasCount(20, selection.VisibleSelectedItems);
        Assert.IsTrue(selection.VisibleSelectedItems.All(row => row.Stared));
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task BatchDeleteUsesConfirmedTargetsAndKeepsLaterSelections()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var confirmed = model.Browser.HistoryItems[0];
        var later = model.Browser.HistoryItems[1];
        model.Selection.EnterMultiSelect(confirmed);
        fixture.ConfirmationDialog.Setup(dialog => dialog.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Callback(() => model.Selection.EnterMultiSelect(later)).ReturnsAsync(true);
        await model.Selection.ConfirmDeleteSelectedCommand.ExecuteAsync(null);

        Assert.IsTrue((await fixture.ReadStoredRecordAsync(confirmed)).IsDeleted);
        Assert.IsFalse((await fixture.ReadStoredRecordAsync(later)).IsDeleted);
        Assert.AreEqual(later.Key, model.Selection.GetTagEditSelection().Single());
        Assert.AreSame(later, model.Selection.VisibleSelectedItems.Single());
        fixture.Logger.VerifyNoOtherCalls();
    }
}
