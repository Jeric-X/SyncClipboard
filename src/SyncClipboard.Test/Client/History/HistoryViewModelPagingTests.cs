using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using System.Collections.ObjectModel;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Commons.ConfigMigration;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.UserServices;
using SyncClipboard.Core.UserServices.ClipboardService;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryViewModelPagingTests
{
    private static readonly int[] ExpectedTitleAndTextMatches = [98, 99];
    private static readonly int[] ExpectedCombinedFilter = [12, 16];
    private static readonly string[] InitialRedFilter = ["Red"];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("项a!_%", "项A!_%", "项A!Xextra")]
    [DataRow("CAFÉ", "cAFÉ", "café")]
    public async Task Search_ShowsAndSelectsTheSameLiteralMatches(string term, string match, string other)
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        fixture.ObserveHistoryUpdates();
        fixture.ViewModel.Filters.SearchText = term;
        await fixture.ReloadAsync();
        var first = new HistoryRecordKey(ProfileType.Text, 0.ToString("D64"));
        var second = new HistoryRecordKey(ProfileType.Text, 1.ToString("D64"));
        await fixture.ViewModel.Actions.SetTitleAsync(first, match);
        await fixture.ViewModel.Actions.SetTitleAsync(second, other);
        Assert.AreEqual(first, fixture.Records.Single().Key);

        await fixture.ReloadAsync();
        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        await fixture.RefreshCountsAsync();
        var visible = fixture.Records.Single();
        Assert.AreEqual(first, visible.Key);
        Assert.IsTrue(visible.IsSelected);
        Assert.AreEqual(1, fixture.ViewModel.Selection.SelectedHistoryCount);
        Assert.AreEqual(1, fixture.ViewModel.Selection.SelectedInCurrentFilterCount);
    }

    [TestMethod]
    public async Task TitleSearch_NormalizesLiveEditsAndDatabaseReloadEqually()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        fixture.ObserveHistoryUpdates();
        fixture.ViewModel.Filters.SearchText = "Cafe\u0301";
        await fixture.ReloadAsync();
        Assert.IsEmpty(fixture.Records);
        var key = new HistoryRecordKey(ProfileType.Text, 0.ToString("D64"));
        await fixture.ViewModel.Actions.SetTitleAsync(key, "Café");
        Assert.AreEqual("Café", fixture.Records.Single().Title);
        await fixture.ReloadAsync();
        Assert.AreEqual("Café", fixture.Records.Single().Title);
        await fixture.ViewModel.Actions.SetTitleAsync(key, "other");
        Assert.IsEmpty(fixture.Records);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnavailableViewportPreloadsOnePageThenFillsAfterLayout(bool metricsAvailable)
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        fixture.MetricsAvailable = metricsAvailable;
        fixture.ViewportHeight = 0;

        await fixture.LoadAsync();
        Assert.HasCount(20, fixture.Records);

        // During layout an extent can arrive before a usable viewport.
        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(0, 0, 20);
        Assert.HasCount(20, fixture.Records);

        fixture.MetricsAvailable = true;
        fixture.ViewportHeight = 50;
        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(0, 50, 20);
        Assert.HasCount(60, fixture.Records);
        Assert.HasCount(60, fixture.Records.Select(record => record.Hash).Distinct().ToArray());
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task FullViewportStopsPreloadingAndScrollLoadsNextPage()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        fixture.MetricsAvailable = true;
        fixture.ViewportHeight = 10;

        await fixture.LoadAsync();
        Assert.HasCount(20, fixture.Records);
        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(0, 10, 20);
        Assert.HasCount(20, fixture.Records);
        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(10, 10, 20);
        Assert.HasCount(40, fixture.Records);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task GridPagesUntilTheRequestedRowsAreComplete()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        fixture.MetricsAvailable = true;
        fixture.ViewportHeight = 15;
        // Six columns need 24 records for four rows, even when the first page already fills the viewport.
        var requested = 24;
        fixture.Window.Setup(window => window.GetPrefetchItemCount(It.IsAny<double>(), It.IsAny<double>()))
            .Returns(() => requested);
        await fixture.LoadAsync();
        Assert.HasCount(40, fixture.Records);

        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(0, 15, 40);
        Assert.HasCount(40, fixture.Records);
        requested = 84;
        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(0, 15, 40);
        Assert.HasCount(100, fixture.Records);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TagFilter_PagesAndKeepsSelectionCountsAcrossFilterChanges()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        fixture.ViewModel.Filters.SelectedTags = InitialRedFilter;
        await fixture.ReloadAsync();
        Assert.HasCount(20, fixture.Records);
        Assert.IsTrue(fixture.Records.All(record => int.Parse(record.Hash) % 2 == 0));
        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(10, 10, 20);
        Assert.HasCount(40, fixture.Records);

        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        await fixture.RefreshCountsAsync();
        Assert.AreEqual(50, fixture.ViewModel.Selection.SelectedHistoryCount);
        Assert.AreEqual(50, fixture.ViewModel.Selection.SelectedInCurrentFilterCount);
        Assert.IsTrue(fixture.ViewModel.Selection.IsCurrentFilterFullySelected);

        var summaryChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ViewModel.Selection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistorySelectionViewModel.IsCurrentFilterFullySelected)
                && fixture.ViewModel.Selection.IsCurrentFilterFullySelected is null)
                summaryChanged.TrySetResult();
        };
        await fixture.ChangeStoredTagsAsync(99, ["Red", "Blue"]);
        await summaryChanged.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);
        Assert.HasCount(40, fixture.Records);
        Assert.AreEqual(50, fixture.ViewModel.Selection.SelectedInCurrentFilterCount);

        fixture.ViewModel.Filters.SelectedTags = ["Blue", "Red"];
        await fixture.ReloadAsync();
        await fixture.RefreshCountsAsync();
        Assert.HasCount(20, fixture.Records);
        Assert.IsTrue(fixture.Records.All(record => int.Parse(record.Hash) % 2 == 0 || int.Parse(record.Hash) % 3 == 0));
        Assert.IsNull(fixture.ViewModel.Selection.IsCurrentFilterFullySelected);
        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(67, fixture.ViewModel.Selection.SelectedHistoryCount);

        fixture.ViewModel.Filters.SelectedTags = [];
        await fixture.ReloadAsync();
        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(100, fixture.ViewModel.Selection.SelectedHistoryCount);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TagFilter_LiveEditsEnterAndLeaveCombinedSearchAndStarredScope()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        fixture.RuntimeConfig.SetConfig(new HistoryWindowConfig { OnlyShowStarred = true });
        fixture.ViewModel.Filters.SelectedTags = InitialRedFilter;
        fixture.ViewModel.Filters.SearchText = "record 1";
        await fixture.ReloadAsync();
        CollectionAssert.AreEqual(ExpectedCombinedFilter, fixture.Records.Select(record => int.Parse(record.Hash)).ToArray());

        var removed = fixture.Records[0].ToHistoryRecord();
        removed.Tags = ["red"];
        fixture.ViewModel.Browser.RecordEntityUpdated(removed);
        Assert.HasCount(1, fixture.Records);
        removed.Tags = ["Red", "Blue"];
        fixture.ViewModel.Browser.RecordEntityUpdated(removed);
        Assert.HasCount(2, fixture.Records);
        var updated = fixture.Records[0].ToHistoryRecord();
        updated.Tags = ["Red"];
        fixture.ViewModel.Browser.RecordEntityUpdated(updated);
        CollectionAssert.AreEqual(updated.Tags, fixture.Records[0].Tags);
        CollectionAssert.AreEqual(updated.Tags, fixture.Records[0].ToHistoryRecord().Tags);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TagBar_SelectsCancelsAndClearsFilterWhenHidden()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        var red = fixture.ViewModel.Filters.TagOptions.Single(option => option.Name == "Red");
        Assert.AreEqual("Red", red.Text);
        fixture.ViewModel.Filters.ShowTagCounts = true;
        Assert.AreEqual("Red (50)", red.Text);
        Assert.AreEqual("Blue (34)", fixture.ViewModel.Filters.TagOptions.Single(option => option.Name == "Blue").Text);

        red.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        Assert.IsTrue(fixture.Records.All(record => record.Tags.Contains("Red")));
        Assert.IsTrue(red.IsSelected);
        red.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        Assert.IsTrue(fixture.Records.Any(record => !record.Tags.Contains("Red")));
        Assert.IsTrue(fixture.ViewModel.Filters.TagOptions.Single(option => option.Name is null).IsSelected);

        red.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        fixture.ViewModel.Filters.ShowTagBar = false;
        await fixture.ReloadAsync();
        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(100, fixture.ViewModel.Selection.SelectedHistoryCount);
        Assert.IsFalse(fixture.ViewModel.Filters.HasTagFilters);
        var reloaded = new ConfigBase(fixture.RuntimeConfig.Path).GetConfig<HistoryWindowConfig>();
        Assert.IsFalse(reloaded.ShowTagBar);
        Assert.IsTrue(reloaded.ShowTagCounts);
        fixture.ViewModel.Filters.ShowTagBar = true;
        Assert.IsTrue(fixture.ViewModel.Filters.HasTagFilters);
        Assert.IsTrue(fixture.ViewModel.Filters.TagOptions.Single(option => option.Name is null).IsSelected);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TagBar_MultipleSelectionCombinesTagsAndRestoresSingleSelection()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        var red = fixture.ViewModel.Filters.TagOptions.Single(option => option.Name == "Red");
        var blue = fixture.ViewModel.Filters.TagOptions.Single(option => option.Name == "Blue");
        var all = fixture.ViewModel.Filters.TagOptions.Single(option => option.Name is null);

        fixture.ViewModel.Filters.MultiTagFilter = true;
        red.IsSelected = true;
        red.SelectCommand.Execute(null);
        blue.IsSelected = true;
        blue.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(67, fixture.ViewModel.Selection.SelectedHistoryCount);
        await fixture.RefreshCountsAsync();
        Assert.AreEqual(string.Format(Strings.HistoryMultiSelectStatus, 67), fixture.ViewModel.Selection.SelectionStatus);
        Assert.IsTrue(fixture.Records.All(record => int.Parse(record.Hash) % 2 == 0 || int.Parse(record.Hash) % 3 == 0));
        Assert.IsTrue(red.IsSelected && blue.IsSelected);
        Assert.IsFalse(all.IsSelected);
        var reloaded = new ConfigBase(fixture.RuntimeConfig.Path);
        Assert.IsTrue(reloaded.GetConfig<HistoryWindowConfig>().MultiTagFilter);
        Assert.HasCount(2, fixture.ViewModel.Filters.SelectedTags);

        blue.IsSelected = false;
        blue.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        await fixture.RefreshCountsAsync();
        Assert.AreEqual(50, fixture.ViewModel.Selection.SelectedInCurrentFilterCount);
        Assert.AreEqual(string.Format(Strings.HistoryMultiSelectFilteredStatus, 67, 50), fixture.ViewModel.Selection.SelectionStatus);
        Assert.IsTrue(fixture.Records.All(record => int.Parse(record.Hash) % 2 == 0));
        Assert.IsTrue(red.IsSelected);
        Assert.IsFalse(blue.IsSelected);

        blue.IsSelected = true;
        blue.SelectCommand.Execute(null);
        await fixture.ViewModel.Filters.SetPinnedTagsAsync(["red", "Red"]);
        fixture.ViewModel.Filters.MultiTagFilter = false;
        await fixture.ReloadAsync();
        await fixture.RefreshCountsAsync();
        Assert.HasCount(1, fixture.ViewModel.Filters.SelectedTags);
        Assert.AreEqual("Red", fixture.ViewModel.Filters.SelectedTags[0]);
        Assert.AreEqual(50, fixture.ViewModel.Selection.SelectedInCurrentFilterCount);
        Assert.IsTrue(fixture.Records.All(record => record.Tags.Contains("Red")));
        Assert.IsFalse(new ConfigBase(fixture.RuntimeConfig.Path).GetConfig<HistoryWindowConfig>().MultiTagFilter);

        all.IsSelected = true;
        all.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(100, fixture.ViewModel.Selection.SelectedHistoryCount);
        Assert.IsEmpty(fixture.ViewModel.Filters.SelectedTags);
        Assert.IsTrue(all.IsSelected);

        fixture.ViewModel.Filters.MultiTagFilter = true;
        red.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        var savedConfig = new ConfigBase(fixture.RuntimeConfig.Path).GetConfig<HistoryWindowConfig>();
        await using var restarted = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        restarted.RuntimeConfig.SetConfig(savedConfig);
        await restarted.LoadAsync();
        await restarted.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(100, restarted.ViewModel.Selection.SelectedHistoryCount);
        Assert.IsTrue(restarted.ViewModel.Filters.MultiTagFilter);
        restarted.Logger.VerifyNoOtherCalls();
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TagBar_HistoryUpdatesPreserveSelectedItemsAndUpdateCountsInPlace()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        fixture.ViewModel.Filters.ShowTagCounts = true;
        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        var options = fixture.ViewModel.Filters.TagOptions;
        var all = options[0];
        var red = options.Single(option => option.Name == "Red");
        var blue = options.Single(option => option.Name == "Blue");
        red.SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        var selectionChanges = 0;
        red.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistoryTagFilter.IsSelected))
                selectionChanges++;
        };
        var textChanges = 0;
        red.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistoryTagFilter.Text))
                textChanges++;
        };
        var collectionChanges = 0;
        options.CollectionChanged += (_, _) => collectionChanges++;

        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        Assert.AreEqual(0, collectionChanges);
        await fixture.ChangeStoredTagsAsync(2, ["Blue"]);
        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        Assert.AreSame(options, fixture.ViewModel.Filters.TagOptions);
        Assert.AreSame(red, options.Single(option => option.Name == "Red"));
        Assert.AreEqual("Red (49)", red.Text);
        Assert.AreEqual("Blue (35)", blue.Text);
        Assert.IsGreaterThan(0, textChanges);
        Assert.AreEqual(0, collectionChanges);

        await fixture.ReplaceTagsAsync("Blue", "Amber");
        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        Assert.AreSame(all, options[0]);
        Assert.AreSame(red, options.Single(option => option.Name == "Red"));
        Assert.AreEqual("Amber (35)", options[1].Text);
        Assert.DoesNotContain(blue, options);
        Assert.IsTrue(red.IsSelected);
        Assert.AreEqual(0, selectionChanges);
        Assert.AreEqual(2, collectionChanges);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TagBar_RefreshCoalescesChangesAndRetainsAnEmptySelectedTag()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.ViewModel.Filters.RefreshTagOptionsAsync();
        fixture.ViewModel.Filters.ShowTagCounts = true;
        fixture.ViewModel.Filters.TagOptions.Single(option => option.Name == "red").SelectCommand.Execute(null);
        await fixture.ReloadAsync();
        var firstResultReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publications = 0;
        fixture.Dispatcher.Setup(value => value.RunOnMainThreadAsync(It.IsAny<Action>())).Returns(async (Action action) =>
        {
            if (Interlocked.Increment(ref publications) == 1)
            {
                firstResultReady.SetResult();
                await releaseFirstResult.Task;
            }
            action();
        });
        var refreshes = new List<Task>();
        try
        {
            for (var i = 0; i < 100; i++)
                refreshes.Add(fixture.ViewModel.Filters.RefreshTagOptionsAsync());
            await firstResultReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);
            await fixture.ReplaceTagsAsync("red", "new");
            for (var i = 0; i < 100; i++)
                refreshes.Add(fixture.ViewModel.Filters.RefreshTagOptionsAsync());
            releaseFirstResult.SetResult();
            await Task.WhenAll(refreshes).WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);
            Assert.AreEqual(2, publications);
            Assert.AreEqual("new (33)", fixture.ViewModel.Filters.TagOptions.Single(option => option.Name == "new").Text);
            var selected = fixture.ViewModel.Filters.TagOptions.Single(option => option.Name == "red");
            Assert.AreEqual("red (0)", selected.Text);
            Assert.IsTrue(selected.IsSelected);
            selected.SelectCommand.Execute(null);
            await fixture.ReloadAsync();
            Assert.HasCount(20, fixture.Records);
            fixture.Logger.VerifyNoOtherCalls();
        }
        finally
        {
            releaseFirstResult.TrySetResult();
            await Task.WhenAll(refreshes);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ContextMenu_StarExportAndDeleteUseTheCurrentSelectionScope(bool multiple)
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var menu = new HistoryContextMenu(fixture.ViewModel.Selection, fixture.ViewModel.Actions, Mock.Of<IHistoryMenuView>());
        var clicked = fixture.Records[0];
        var targets = multiple ? new[] { fixture.Records[1], fixture.Records[2] } : [clicked];
        if (multiple)
        {
            var (_, enterCommand, enterParameter) = menu.RecordCommands(targets[0])
                .Single(item => item.Text == SyncClipboard.Core.I18n.Strings.HistoryMultiSelectEnter);
            enterCommand!.Execute(enterParameter);
            Assert.IsTrue(fixture.ViewModel.Selection.IsMultiSelecting);
            CollectionAssert.AreEqual(new[] { targets[0].Key }, fixture.ViewModel.Selection.GetTagEditSelection());
            fixture.ViewModel.Selection.EnterMultiSelect(targets[1]);
        }
        var commands = menu.RecordCommands(clicked);
        var (_, starCommand, starParameter) = commands.Single(item => item.Text == SyncClipboard.Core.I18n.Strings.HistoryMultiSelectStar);
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)starCommand!).ExecuteAsync(starParameter);
        foreach (var record in targets)
            Assert.IsTrue((await fixture.ReadStoredRecordAsync(record)).Stared);
        var untouched = multiple ? clicked : fixture.Records[1];
        Assert.IsFalse((await fixture.ReadStoredRecordAsync(untouched)).Stared);

        IReadOnlyList<HistoryRecordKey>? exported = null;
        fixture.ExportDialog.Setup(dialog => dialog.ShowAsync(It.IsAny<IReadOnlyList<HistoryRecordKey>?>(), true))
            .Callback<IReadOnlyList<HistoryRecordKey>?, bool>((keys, _) => exported = keys)
            .Returns(Task.CompletedTask);
        var (_, exportCommand, exportParameter) = commands.Single(item => item.Text == SyncClipboard.Core.I18n.Strings.HistoryExportSelected);
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)exportCommand!).ExecuteAsync(exportParameter);
        Assert.IsNotNull(exported);
        CollectionAssert.AreEquivalent(targets.Select(record => record.Key).ToArray(), exported.ToArray());

        var (_, deleteCommand, deleteParameter) = commands.Single(item => item.Text == SyncClipboard.Core.I18n.Strings.HistoryMultiSelectDelete);
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)deleteCommand!).ExecuteAsync(deleteParameter);
        foreach (var record in targets)
            Assert.IsTrue((await fixture.ReadStoredRecordAsync(record)).IsDeleted);
        Assert.IsFalse((await fixture.ReadStoredRecordAsync(untouched)).IsDeleted);
        fixture.ConfirmationDialog.Verify(dialog => dialog.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>()),
            multiple ? Times.Exactly(2) : Times.Never());
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TitleSearch_PagesAndCountsMatchingTitlesAlongsideOriginalText()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        for (var index = 0; index < 50; index++)
            await fixture.ViewModel.Actions.SetTitleAsync(new(ProfileType.Text, index.ToString("D64")), "Shared title");
        // This record matches by its original text, even with a different title.
        await fixture.ViewModel.Actions.SetTitleAsync(new(ProfileType.Text, 99.ToString("D64")), "other");
        await fixture.ViewModel.Actions.SetTitleAsync(new(ProfileType.Text, 98.ToString("D64")), "record 99");
        fixture.ViewModel.Filters.SearchText = "SHARED TITLE";
        await fixture.ReloadAsync();
        Assert.HasCount(20, fixture.Records);
        await fixture.ViewModel.Browser.NotifyScrollPositionAsync(10, 10, 20);
        Assert.HasCount(40, fixture.Records);
        await fixture.ViewModel.Selection.SetCurrentFilterSelectionAsync(true);
        Assert.AreEqual(50, fixture.ViewModel.Selection.SelectedInCurrentFilterCount);
        fixture.ObserveHistoryUpdates();
        var countsChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ViewModel.Selection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistorySelectionViewModel.SelectedInCurrentFilterCount)
                && fixture.ViewModel.Selection.SelectedInCurrentFilterCount == 49)
                countsChanged.TrySetResult();
        };
        await fixture.ViewModel.Actions.SetTitleAsync(new(ProfileType.Text, 49.ToString("D64")), "out of filter");
        await countsChanged.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);
        Assert.HasCount(40, fixture.Records);

        fixture.ViewModel.Filters.SearchText = "record 99";
        await fixture.ReloadAsync();
        CollectionAssert.AreEqual(ExpectedTitleAndTextMatches, fixture.Records.Select(record => int.Parse(record.Hash)).ToArray());
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task TitleEdits_UpdateSearchAndPreviewWithinTagAndStarredFilters()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        fixture.ObserveHistoryUpdates();
        fixture.RuntimeConfig.SetConfig(new HistoryWindowConfig { OnlyShowStarred = true });
        fixture.ViewModel.Filters.SelectedTags = InitialRedFilter;
        fixture.ViewModel.Filters.SearchText = "title";
        await fixture.ReloadAsync();
        Assert.IsEmpty(fixture.Records);

        var key = new HistoryRecordKey(ProfileType.Text, 0.ToString("D64"));
        await fixture.ViewModel.Actions.SetTitleAsync(key, " First title ");
        Assert.HasCount(1, fixture.Records);
        var displayed = fixture.Records[0];
        Assert.AreEqual("First title", displayed.Title);
        Assert.IsTrue(displayed.HasTitle);
        Assert.AreEqual("record 0", displayed.Text);
        Assert.AreEqual("First title", displayed.ToHistoryRecord().Title);
        await fixture.ViewModel.Actions.SetTitleAsync(key, "Second title");
        Assert.AreSame(displayed, fixture.Records[0]);
        Assert.AreEqual("Second title", displayed.Title);
        await fixture.ViewModel.Actions.SetTitleAsync(new(ProfileType.Text, 1.ToString("D64")), "Excluded title");
        Assert.HasCount(1, fixture.Records);
        await fixture.ViewModel.Actions.SetTitleAsync(key, "");
        Assert.IsEmpty(fixture.Records);
        await fixture.ReloadAsync();
        Assert.IsEmpty(fixture.Records);
        Assert.AreEqual("", (await fixture.ReadStoredRecordAsync(displayed)).Title);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("offline")]
    [DataRow("unsupported")]
    [DataRow("pending")]
    public async Task TitleEdit_SavesLocallyWhenServerCapabilityIsUnavailable(string capabilityState)
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var remote = new Mock<IRemoteClipboardServer>();
        var server = remote.As<IOfficialSyncServer>();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var discovery = server.Setup(value => value.SupportsHistoryTitleAsync(It.IsAny<CancellationToken>()));
        if (capabilityState == "offline")
            discovery.ThrowsAsync(new HttpRequestException("offline"));
        else if (capabilityState == "pending")
            discovery.Returns(pending.Task);
        else
            discovery.ReturnsAsync(false);
        fixture.SetServer(remote.Object);
        var key = new HistoryRecordKey(ProfileType.Text, 0.ToString("D64"));
        await fixture.ViewModel.Actions.SetTitleAsync(key, "Offline title")
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);
        var record = await fixture.Manager.GetSyncSnapshotAsync(key, TestContext.CancellationTokenSource.Token);
        Assert.IsNotNull(record);
        Assert.AreEqual("Offline title", record.Title);
        Assert.AreEqual("record 0", record.Text);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("Image title")]
    public async Task RecordTitle_PreservesUnknownClearAndTitledStates(string? title)
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var record = new HistoryRecordVM(new HistoryRecord { Title = title, Text = "image.png", Type = ProfileType.Image });
        Assert.AreEqual(title, record.ToHistoryRecord().Title);
        Assert.AreEqual(!string.IsNullOrEmpty(title), record.HasTitle);
        Assert.AreEqual(record.HasTitle ? Strings.HistoryEditTitle : Strings.HistoryAddTitle, record.TitleActionText);
        Assert.AreEqual(record.HasTitle ? title : Strings.HistoryFilterImage, record.PreviewHeading);
        Assert.AreEqual(record.HasTitle ? title : "image.png", record.GalleryName);
        Assert.AreEqual($"PNG · 0 B · {record.RelativeTime}", record.PreviewDetails);
        record.Update(new HistoryRecordVM(new HistoryRecord { Title = "", Text = "image.png", Type = ProfileType.Image }));
        Assert.IsFalse(record.HasTitle);
        Assert.AreEqual(Strings.HistoryFilterImage, record.PreviewHeading);
        Assert.AreEqual("image.png", record.GalleryName);
        Assert.AreEqual("", record.Title);
        Assert.AreEqual("image.png", record.Text);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task TransferListStaysLoadingUntilTheInitialRowsAreVisible(int loadedRows)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        var queue = fixture.PauseTransfers();
        string[] uploads = ["upload", "second upload"];
        foreach (var text in uploads)
            await queue.EnqueueUpload(new TextProfile(text), ct: token);
        fixture.SetFilterWithoutReload(HistoryFilterType.Transferring);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dispatcher.Setup(d => d.RunOnMainThreadAsync(It.IsAny<Func<Task>>())).Returns<Func<Task>>(async apply =>
        {
            if (fixture.Records.Count == loadedRows)
            {
                pending.TrySetResult();
                await resume.Task;
            }
            await apply();
        });

        var selection = fixture.ViewModel.Selection;
        var reload = fixture.ReloadAsync();
        try
        {
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.IsTrue(fixture.ViewModel.Browser.IsLoading);
            Assert.IsFalse(fixture.ViewModel.Browser.IsEmpty);
            Assert.IsFalse(selection.ToggleCurrentFilterSelectionCommand.CanExecute(null));
            if (loadedRows == 1)
            {
                selection.EnterMultiSelect(fixture.Records.Single());
                await selection.SetCurrentFilterSelectionAsync(false);
                Assert.AreEqual(1, selection.SelectedHistoryCount);
            }
        }
        finally
        {
            resume.TrySetResult();
            await reload.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        Assert.IsFalse(fixture.ViewModel.Browser.IsLoading);
        CollectionAssert.AreEquivalent(uploads, fixture.Records.Select(row => row.Text).ToArray());
        Assert.AreEqual(loadedRows, selection.SelectedInCurrentFilterCount);
        Assert.IsTrue(selection.ToggleCurrentFilterSelectionCommand.CanExecute(null));
        if (!selection.IsMultiSelecting)
            selection.EnterMultiSelect(fixture.Records[0]);
        await selection.ToggleCurrentFilterSelectionCommand.ExecuteAsync(null);
        Assert.AreEqual(2, selection.SelectedHistoryCount);
        Assert.IsTrue(selection.IsCurrentFilterFullySelected);
    }

    [TestMethod]
    public async Task TransferBadgeCountsDistinctQueuedTasksOutsideTheCurrentCategoryAndClearsOnCancellation()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await Fixture.CreateAsync(token);
        fixture.SetFilterWithoutReload(HistoryFilterType.Image);
        var queue = fixture.PauseTransfers();
        var transfers = fixture.ViewModel.Transfers;
        var upload = new TextProfile("upload");
        await queue.EnqueueUpload(upload, ct: token);
        await queue.EnqueueUpload(upload, ct: token);
        await fixture.ReloadAsync();
        Assert.IsEmpty(fixture.Records);
        Assert.AreEqual(1, transfers.ActiveCount);
        Assert.IsTrue(transfers.HasActiveTransfers);

        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var empty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transfers.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(transfers.ActiveCount))
                return;
            if (transfers.ActiveCount == 2)
                both.TrySetResult();
            if (transfers.ActiveCount == 0)
                empty.TrySetResult();
        };
        await queue.EnqueueDownload(new TextProfile("download"), ct: token);
        await both.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        queue.ClearQueue();
        await empty.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.IsFalse(transfers.HasActiveTransfers);
        Assert.IsEmpty(fixture.Records);
    }

    [TestMethod]
    public async Task FilePreviewUsesOriginalExtensionBeforeDownloadAndIgnoresTitleAndGroupSuffixes()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        var record = new HistoryRecordVM(new HistoryRecord
        {
            Title = "Archive.txt",
            Text = "bundle.tar.Gz",
            Type = ProfileType.File,
            IsLocalFileReady = false,
            Size = 1024
        });
        Assert.AreEqual("Archive.txt", record.PreviewHeading);
        Assert.AreEqual($"GZ · 1 KB · {record.RelativeTime}", record.PreviewDetails);
        record.Text = "README";
        Assert.AreEqual($"{Strings.HistoryFilterFile} · 1 KB · {record.RelativeTime}", record.PreviewDetails);
        record.Type = ProfileType.Group;
        record.Text = "one.txt\ntwo.pdf";
        Assert.AreEqual($"{Strings.HistoryFilterFile} · 1 KB · {record.RelativeTime}", record.PreviewDetails);
    }

    public sealed class Fixture : IAsyncDisposable
    {
        private readonly HistoryDbContext db = new();
        private readonly SemaphoreSlim semaphore = new(1, 1);
        private readonly ServiceProvider services;
        public Mock<IHistoryWindow> Window { get; } = new();
        public Mock<IHistoryExportDialog> ExportDialog { get; } = new();
        public Mock<IMainWindowDialog> ConfirmationDialog { get; } = new();
        private readonly AppCore? previousApp = AppCore.TryGetCurrent();
        public HistoryManager Manager { get; } = (HistoryManager)RuntimeHelpers.GetUninitializedObject(typeof(HistoryManager));
        public ConfigManager Config => services.GetRequiredService<ConfigManager>();
        public HistoryViewModel ViewModel { get; }
        public ReadOnlyObservableCollection<HistoryRecordVM> Records => ViewModel.Browser.HistoryItems;
        public SemaphoreSlim DatabaseLock => semaphore;
        private readonly string userConfigPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        public ConfigBase RuntimeConfig { get; } = CreateRuntimeConfig();
        public Mock<IThreadDispatcher> Dispatcher { get; } = new();
        public Mock<ILogger> Logger { get; } = new();
        public bool MetricsAvailable { get; set; }
        public double ViewportHeight { get; set; }

        private static ConfigBase CreateRuntimeConfig()
        {
            var path = Path.GetTempFileName();
            File.WriteAllText(path, "{}");
            return new ConfigBase(path);
        }

        private Fixture(Action<IServiceCollection>? configure)
        {
            // Keep application startup, user configuration, and the real history database out of this test.
            var profileEnv = Mock.Of<IProfileEnv>(env => env.GetHistoryPersistentDir() == Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
            ConfirmationDialog.Setup(dialog => dialog.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            var collection = new ServiceCollection();
            AppCore.ConfigCommonService(collection);
            AppCore.ConfigurateViewModels(collection);
            collection
                .AddSingleton(sp => new ConfigManager(userConfigPath, sp.GetRequiredService<SyncClipboardConfigUpgrader>()))
                .AddKeyedSingleton(Env.RuntimeConfigName, RuntimeConfig)
                .AddSingleton(Manager)
                .AddSingleton<HistoryService>()
                .AddSingleton<ForegroundWindowTrackingService>()
                .AddSingleton(Mock.Of<IForegroundWindowMonitor>())
                .AddSingleton(Mock.Of<INativeWindowController>())
                .AddSingleton(Mock.Of<ICaretPositionProvider>())
                .AddSingleton(Mock.Of<IMousePositionProvider>())
                .AddSingleton(Mock.Of<IPermissionProvider>())
                .AddSingleton(Mock.Of<ITrayIcon>())
                .AddSingleton(Mock.Of<IClipboardChangingListener>())
                .AddSingleton(Logger.Object)
                .AddSingleton(Dispatcher.Object)
                .AddSingleton(profileEnv)
                .AddSingleton(ExportDialog.Object)
                .AddKeyedSingleton<IMainWindowDialog>("HistoryWindow", ConfirmationDialog.Object);
            configure?.Invoke(collection);
            services = collection.BuildServiceProvider();
            var app = (AppCore)RuntimeHelpers.GetUninitializedObject(typeof(AppCore));
            SetField(app, "<Services>k__BackingField", services);
            SetField(app, "<Logger>k__BackingField", Logger.Object);
            typeof(AppCore).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, app);
            SetField(Manager, "_dbContextFactory", HistoryTestDatabase.CreateFactory(db));
            SetField(Manager, "_dbSemaphore", semaphore);
            SetField(Manager, "_profileEnv", profileEnv);
            SetField(Manager, "_runtimeHistoryConfig", new RuntimeHistoryConfig());
            Dispatcher.Setup(value => value.RunOnMainThreadAsync(It.IsAny<Action>()))
                .Returns((Action action) =>
                {
                    action();
                    return Task.CompletedTask;
                });
            ViewModel = services.GetRequiredService<HistoryViewModel>();
            Window.Setup(value => value.GetVisibleHistoryRecords()).Returns([]);
            Window.Setup(value => value.GetScrollViewMetrics(out It.Ref<double>.IsAny, out It.Ref<double>.IsAny,
                out It.Ref<double>.IsAny)).Returns((out double offset, out double viewport, out double extent) =>
                {
                    offset = 0;
                    viewport = ViewportHeight;
                    extent = Records.Count;
                    return MetricsAvailable;
                });
            ViewModel.Attach(Window.Object);
        }

        public static async Task<Fixture> CreateAsync(CancellationToken token, Action<IServiceCollection>? configure = null)
        {
            var fixture = new Fixture(configure);
            fixture.db.Database.SetConnectionString("Data Source=:memory:");
            await fixture.db.Database.OpenConnectionAsync(token);
            await fixture.db.Database.EnsureCreatedAsync(token);
            var now = DateTime.UtcNow;
            fixture.db.HistoryRecords.AddRange(Enumerable.Range(0, 100).Select(index => new HistoryRecord
            {
                Type = ProfileType.Text,
                Hash = index.ToString("D64"),
                Text = $"record {index}",
                Timestamp = now.AddMinutes(-index),
                LastAccessed = now.AddMinutes(-index),
            }));
            await fixture.db.SaveChangesAsync(token);
            return fixture;
        }

        public void ObserveHistoryUpdates() => Manager.HistoryUpdated += ViewModel.Browser.RecordEntityUpdated;

        public HistoryTransferQueue PauseTransfers()
        {
            var queue = services.GetRequiredService<HistoryTransferQueue>();
            SetField(queue, "_isQueueStopped", true);
            Dispatcher.Setup(value => value.RunOnMainThreadAsync(It.IsAny<Func<Task>>()))
                .Returns<Func<Task>>(action => action());
            return queue;
        }

        public void SetServer(IRemoteClipboardServer server)
        {
            SetField(services.GetRequiredService<RemoteClipboardServerFactory>(), "_current", server);
            ViewModel.Transfers.EnableSyncHistory = true;
        }

        public Task<HistoryRecord> ReadStoredRecordAsync(HistoryRecordVM record) =>
            db.HistoryRecords.AsNoTracking().SingleAsync(item => item.Hash == record.Hash && item.Type == record.Type);

        public void AttachWindow(IHistoryWindow window) => ViewModel.Attach(window);

        public Task LoadAsync() => ViewModel.Browser.LoadPagesAsync(CancellationToken.None);

        public async Task LoadGalleryAsync(int count)
        {
            SetFilterWithoutReload(HistoryFilterType.Image);
            await LoadAsync();
            for (var i = 0; i < count; i++)
                Publish(new HistoryRecordVM(new HistoryRecord { Type = ProfileType.Image, Hash = i.ToString("D64") }));
        }

        public async Task SetRecordTextAsync(Func<int, string> text)
        {
            foreach (var record in db.HistoryRecords.Local)
                record.Text = text(int.Parse(record.Hash));
            await db.SaveChangesAsync();
        }

        public async Task ReplaceTagsAsync(string oldTag, string newTag)
        {
            foreach (var record in db.HistoryRecords.Local)
                record.Tags = record.Tags?.Select(tag => tag == oldTag ? newTag : tag).ToArray();
            await db.SaveChangesAsync();
        }

        public async Task AddTagsAsync()
        {
            foreach (var record in db.HistoryRecords)
            {
                var index = int.Parse(record.Hash);
                record.Tags = index % 2 == 0 ? index % 3 == 0 ? ["Red", "Blue"] : ["Red"]
                    : index % 3 == 0 ? ["Blue"] : ["red"];
                record.Stared = index % 4 == 0;
            }
            await db.SaveChangesAsync();
        }

        public async Task ChangeStoredTagsAsync(int index, string[] tags)
        {
            var record = await db.HistoryRecords.SingleAsync(record => record.Hash == index.ToString("D64"));
            record.Tags = tags;
            await db.SaveChangesAsync();
            ViewModel.Browser.RecordEntityUpdated(record);
        }

        public Task ReloadAsync() => ViewModel.Browser.Reload();

        public Task RefreshCountsAsync() => ViewModel.Selection.RefreshSelectionSummaryAsync();

        public void Publish(HistoryRecordVM row) => ViewModel.Browser.RecordUpdated(row);

        public void SetFilterWithoutReload(HistoryFilterType kind) =>
            SetField(ViewModel.Filters.Categories, "selected", kind == HistoryFilterType.Transferring
                ? ViewModel.Filters.Categories.Transfers : ViewModel.Filters.Categories.Options.Single(item => item.Kind == kind));

        private static void SetField<T>(object target, string name, T value) => target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

        public async ValueTask DisposeAsync()
        {
            typeof(AppCore).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, previousApp);
            ViewModel.Browser.StopTransferUpdates();
            await ViewModel.Filters.RefreshTagOptionsAsync();
            await db.DisposeAsync();
            await services.DisposeAsync();
            semaphore.Dispose();
            File.Delete(RuntimeConfig.Path);
            File.Delete(userConfigPath);
        }
    }
}
