using Moq;
using SyncClipboard.Core.ViewModels.Sub;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryViewModelSelectionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    public async Task NativeFolderPickerKeepsHistoryVisibleAcrossFocusChanges()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var viewModel = fixture.ViewModel;
        viewModel.IsTopmost = false;
        viewModel.CloseWhenLostFocus = true;
        using (viewModel.HoldForNativeFolderPicker())
        {
            viewModel.OnGotFocus();
            viewModel.OnLostFocus();
            fixture.Window.Verify(value => value.Hide(), Times.Never);
        }
    }

    [TestMethod]
    public async Task SwitchingToTransfersCannotSelectOldRowsWhileWaitingForACanceledPage()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        await fixture.LoadAsync();
        var browser = fixture.ViewModel.Browser;
        var first = fixture.Records[0];
        var selection = fixture.ViewModel.Selection;
        selection.EnterMultiSelect(first);
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.ReloadFinished += () => reloaded.TrySetResult();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pageToken = default;
        var page = browser.Loader.Run(token =>
        {
            pageToken = token;
            return release.Task;
        });

        fixture.ViewModel.Filters.Categories.ShowTransfersCommand.Execute(null);
        try
        {
            Assert.IsTrue(pageToken.IsCancellationRequested);
            Assert.IsFalse(reloaded.Task.IsCompleted);
            Assert.AreSame(first, fixture.Records[0]);
            await selection.SetCurrentFilterSelectionAsync(true);
            CollectionAssert.AreEqual(new[] { first.Key }, selection.GetTagEditSelection());
            Assert.IsFalse(selection.ToggleCurrentFilterSelectionCommand.CanExecute(null));
            Assert.AreEqual(0, selection.SelectedInCurrentFilterCount);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(page, reloaded.Task).WaitAsync(Timeout, Token);
        }
        Assert.IsEmpty(fixture.Records);
        CollectionAssert.AreEqual(new[] { first.Key }, selection.GetTagEditSelection());
        Assert.AreEqual(0, selection.SelectedInCurrentFilterCount);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ScrollDoesNotStartAnotherPageBeforePendingReloadResetsTheList(bool supersedeReload)
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        await fixture.LoadAsync();
        var browser = fixture.ViewModel.Browser;
        var initialCount = fixture.Records.Count;
        int? countAtReset = null;
        fixture.Window.Setup(window => window.ScrollToTop()).Callback(() => countAtReset = fixture.Records.Count);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = browser.Loader.Run(_ => release.Task);
        var pending = new PausedContinuation(browser.Reload);
        try
        {
            if (supersedeReload)
            {
                var superseded = pending;
                pending = new PausedContinuation(browser.Reload);
                await superseded.ResumeAsync(Token);
            }
        }
        finally
        {
            release.TrySetResult();
            await page.WaitAsync(Timeout, Token);
        }

        // The old page has exited, but the latest reload has not reset the cursor/list.
        await browser.NotifyScrollPositionAsync(90, 10, 100).WaitAsync(Timeout, Token);
        Assert.IsNull(countAtReset);
        Assert.HasCount(initialCount, fixture.Records);

        await pending.ResumeAsync(Token);
        Assert.AreEqual(0, countAtReset);
        Assert.HasCount(initialCount, fixture.Records);
        fixture.Logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReloadLogsFailureWithoutFaultingAndCanRetry(bool failBeforeReloadBody)
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var browser = fixture.ViewModel.Browser;
        var logger = fixture.Logger;
        logger.Setup(value => value.WriteAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        fixture.Window.Setup(value => value.ScrollToTop()).Throws(new InvalidOperationException("Reset failed"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = failBeforeReloadBody ? browser.Loader.Run(async token =>
        {
            using var registration = token.Register(() => throw new InvalidOperationException("Cancel callback failed"));
            await release.Task;
        }) : Task.CompletedTask;

        try
        {
            await browser.Reload().WaitAsync(Timeout, Token);
            var expectedMessage = failBeforeReloadBody ? "Cancel callback failed" : "Reset failed";
            logger.Verify(value => value.WriteAsync("Failed to reload history:",
                It.Is<string>(message => message.Contains(expectedMessage) && message.Contains(nameof(InvalidOperationException)))), Times.Once);
        }
        finally
        {
            release.TrySetResult();
            await page.WaitAsync(Timeout, Token);
        }

        fixture.Window.Setup(value => value.ScrollToTop());
        await browser.Reload().WaitAsync(Timeout, Token);
        Assert.IsNotEmpty(fixture.Records);
        logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task LiveUpdatesDeferSelectionCountsUntilTheBatchEnds()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var model = fixture.ViewModel;
        model.Filters.SearchText = "record";
        await fixture.ReloadAsync();
        await model.Selection.SetCurrentFilterSelectionAsync(true);
        var changed = fixture.Records.Take(3).Select(row => row.ToHistoryRecord()).ToArray();
        await fixture.SetRecordTextAsync(index => index < changed.Length ? "hidden" : $"record {index}");

        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.Selection.PropertyChanged += (_, _) =>
        {
            if (model.Selection.SelectedInCurrentFilterCount == 97)
                refreshed.TrySetResult();
        };
        var batch = new PausedContinuation(() =>
        {
            foreach (var record in changed)
            {
                record.Text = "hidden";
                fixture.Publish(new HistoryRecordVM(record));
            }
            return refreshed.Task;
        });

        Assert.AreEqual(100, model.Selection.SelectedInCurrentFilterCount);
        await batch.ResumeAsync(Token);
        Assert.AreEqual(97, model.Selection.SelectedInCurrentFilterCount);
        Assert.AreEqual(100, model.Selection.SelectedHistoryCount);
        fixture.Logger.VerifyNoOtherCalls();
    }

    // Pause only the first continuation. Let the rest of the operation run normally.
    private sealed class PausedContinuation : SynchronizationContext
    {
        private readonly TaskCompletionSource<Action> continuation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task completion;

        public PausedContinuation(Func<Task> start)
        {
            var original = Current;
            try
            {
                SetSynchronizationContext(this);
                completion = start();
            }
            finally
            {
                SetSynchronizationContext(original);
            }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (!continuation.TrySetResult(() => callback(state)))
                base.Post(callback, state);
        }

        public async Task ResumeAsync(CancellationToken token)
        {
            var resume = await continuation.Task.WaitAsync(Timeout, token);
            resume();
            await completion.WaitAsync(Timeout, token);
        }
    }

    [TestMethod]
    [DataRow(2, 2, 3)]
    [DataRow(19, 19, 18)]
    [DataRow(3, 1, 3)]
    public async Task DeletingRecordPreservesPreviewOrSelectsItsNeighbor(int selected, int removed, int expected)
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var selection = fixture.ViewModel.Selection;
        fixture.Manager.HistoryRemoved += fixture.ViewModel.Browser.OnHistoryRemoved;

        // Loading the page can finish before the first row is automatically selected.
        var initialSelection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        selection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(selection.SelectedItem) && selection.SelectedItem is not null)
                initialSelection.TrySetResult();
        };
        await fixture.LoadAsync();
        await initialSelection.Task.WaitAsync(Timeout, Token);

        selection.SelectedItem = fixture.Records[selected];
        var target = fixture.Records[expected];
        var deleted = fixture.Records[removed];
        await selection.DeleteItem(deleted);
        Assert.DoesNotContain(deleted, fixture.Records);
        Assert.AreSame(target, selection.PreviewedHistoryItem);
    }
}
