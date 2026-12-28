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
            model.RecordEntityUpdated(updated);
            updated.Title = "latest";
            model.RecordEntityUpdated(updated);
            model.RecordEntityUpdated(removed);
            model.OnHistoryRemoved(removed);
        }
        finally
        {
            fixture.DatabaseLock.Release();
        }

        await reload.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.HasCount(19, model.HistoryItems);
        Assert.AreEqual("latest", model.HistoryItems.Single(item => item.Hash == updated.Hash).Title);
        removed.IsDeleted = true;
        model.RecordEntityUpdated(removed);
        Assert.IsFalse(model.HistoryItems.Any(item => item.Hash == removed.Hash));
        await model.NotifyScrollPositionAsync(10, 10, 19);
        Assert.HasCount(39, model.HistoryItems.Select(item => item.Key).Distinct().ToArray());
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
        model.SelectedItem = row;
        var changed = row.ToHistoryRecord();
        changed.LastAccessed = first.LastAccessed;
        model.RecordEntityUpdated(changed);
        Assert.AreSame(row, model.HistoryItems[0]);
        Assert.AreSame(first, model.HistoryItems[1]);
        Assert.AreEqual(first.FullDateTime, row.FullDateTime);
        Assert.AreSame(row, model.SelectedItem);

        changed.LastAccessed = first.LastAccessed.AddMinutes(-5).AddSeconds(1);
        model.RecordEntityUpdated(changed);
        Assert.AreSame(row, model.HistoryItems[5]);
        Assert.AreSame(row, model.SelectedItem);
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
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.IsLoading) && !model.IsLoading)
                loaded.TrySetResult();
        };
        foreach (var item in model.HistoryItems.ToArray())
            model.OnHistoryRemoved(item.ToHistoryRecord());

        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.HasCount(20, model.HistoryItems);
        Assert.AreEqual("record 20", model.HistoryItems[0].Text);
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
