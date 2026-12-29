using Moq;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Shared.Profiles;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryLiveRowsTests
{
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    public async Task DisposingHistoryWindowStopsPendingAndFutureTransferConfigUpdates()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var model = fixture.ViewModel;
        fixture.RuntimeConfig.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = true });
        model.Transfers.Start();
        Assert.IsTrue(model.Transfers.EnableSyncHistory);
        fixture.RuntimeConfig.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = false });
        Assert.IsFalse(model.Transfers.EnableSyncHistory);

        var pending = new Queue<Action>();
        fixture.Dispatcher.Setup(dispatcher => dispatcher.RunOnMainThreadAsync(It.IsAny<Action>()))
            .Returns<Action>(action =>
            {
                pending.Enqueue(action);
                return Task.CompletedTask;
            });
        fixture.RuntimeConfig.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = true });
        model.Dispose();
        while (pending.TryDequeue(out var update))
            update();
        Assert.IsFalse(model.Transfers.EnableSyncHistory);

        fixture.RuntimeConfig.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = false });
        fixture.RuntimeConfig.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = true });
        Assert.IsEmpty(pending);
    }

    [TestMethod]
    public async Task ClosingDuringRefreshDoesNotReopenTheResultSet()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        await fixture.LoadAsync();
        var browser = fixture.ViewModel.Browser;
        var first = fixture.Records[0];
        await fixture.DatabaseLock.WaitAsync(Token);
        var refresh = browser.Refresh();
        try
        {
            fixture.ViewModel.Dispose();
        }
        finally
        {
            fixture.DatabaseLock.Release();
        }

        await refresh.WaitAsync(TimeSpan.FromSeconds(5), Token);
        fixture.Window.Verify(window => window.ScrollToTop(), Times.Never);
        Assert.AreSame(first, fixture.Records[0]);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task DelayedPageKeepsLatestEditAndCannotRestoreDeletedRows()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var model = fixture.ViewModel;
        await fixture.LoadAsync();
        var updated = fixture.Records[0].ToHistoryRecord();
        var removed = fixture.Records[1].ToHistoryRecord();

        await fixture.DatabaseLock.WaitAsync(Token);
        var reload = fixture.ReloadAsync();
        try
        {
            updated.Title = "changed";
            model.Browser.RecordEntityUpdated(updated);
            updated.Title = "latest";
            model.Browser.RecordEntityUpdated(updated);
            model.Browser.RecordEntityUpdated(removed);
            model.Browser.OnHistoryRemoved(removed);
        }
        finally
        {
            fixture.DatabaseLock.Release();
        }

        await reload.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.HasCount(19, model.Browser.HistoryItems);
        Assert.AreEqual("latest", model.Browser.HistoryItems.Single(item => item.Hash == updated.Hash).Title);
        removed.IsDeleted = true;
        model.Browser.RecordEntityUpdated(removed);
        Assert.IsFalse(model.Browser.HistoryItems.Any(item => item.Hash == removed.Hash));
        await model.Browser.NotifyScrollPositionAsync(10, 10, 19);
        Assert.HasCount(39, model.Browser.HistoryItems.Select(item => item.Key).Distinct().ToArray());
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task LastAccessedUpdateMovesThePreviewedRowInPlaceAndBreaksTiesById()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        fixture.RuntimeConfig.SetConfig(new HistoryWindowConfig { SortByLastAccessed = true });
        await fixture.LoadAsync();
        var model = fixture.ViewModel;
        var row = fixture.Records[10];
        var first = fixture.Records[0];
        model.Selection.SelectedItem = row;
        var changed = row.ToHistoryRecord();
        changed.LastAccessed = first.LastAccessed;
        model.Browser.RecordEntityUpdated(changed);
        Assert.AreSame(row, model.Browser.HistoryItems[0]);
        Assert.AreSame(first, model.Browser.HistoryItems[1]);
        Assert.AreEqual(first.FullDateTime, row.FullDateTime);
        Assert.AreSame(row, model.Selection.SelectedItem);

        changed.LastAccessed = first.LastAccessed.AddMinutes(-5).AddSeconds(1);
        model.Browser.RecordEntityUpdated(changed);
        Assert.AreSame(row, model.Browser.HistoryItems[5]);
        Assert.AreSame(row, model.Selection.SelectedItem);
        Assert.AreEqual(changed.LastAccessed, row.ToHistoryRecord().LastAccessed);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task RemovingAnEntirePageAutomaticallyDisplaysTheNextRecords()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var model = fixture.ViewModel;
        await fixture.LoadAsync();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.Browser.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Browser.IsLoading) && !model.Browser.IsLoading)
                loaded.TrySetResult();
        };
        foreach (var item in model.Browser.HistoryItems.ToArray())
            model.Browser.OnHistoryRemoved(item.ToHistoryRecord());

        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.HasCount(20, model.Browser.HistoryItems);
        Assert.AreEqual("record 20", model.Browser.HistoryItems[0].Text);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(TransferType.Upload)]
    [DataRow(TransferType.Download)]
    public async Task ProgressFromAnEarlierTransferCannotOverwriteARetry(TransferType type)
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var queued = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dispatcher.Setup(d => d.RunOnMainThreadAsync(It.IsAny<Action>())).Returns((Action action) =>
        {
            if (!queued.TrySetResult(action))
                action();
            return Task.CompletedTask;
        });
        var row = new HistoryRecordVM(new HistoryRecord { Type = ProfileType.Text, Hash = "ABC" });
        var transfer = new TransferTask { Type = type, Status = TransferTaskStatus.Running, Progress = 35 };
        row.UpdateFromTask(transfer);
        Assert.IsFalse(row.IsDownloadPending || row.IsUploadPending);
        IProgress<HttpDownloadProgress> reporter = transfer.ProgressReporter;
        reporter.Report(new HttpDownloadProgress { BytesReceived = 70, TotalBytesToReceive = 100 });
        var delayed = await queued.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        transfer.Status = TransferTaskStatus.WaitForRetry;
        row.UpdateFromTask(transfer);
        Assert.IsTrue(row.IsDownloadPending || row.IsUploadPending);
        row.UpdateFromTask(new TransferTask { Type = type, Status = TransferTaskStatus.Running });
        delayed();
        Assert.IsTrue(row.IsDownloadPending || row.IsUploadPending);
        Assert.AreEqual(0d, row.UploadProgress + row.DownloadProgress);
        row.DetachProgress();
    }
}
