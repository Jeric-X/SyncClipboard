using Moq;
using SyncClipboard.Core.ViewModels.Sub;
using Fixture = SyncClipboard.Test.Client.History.HistoryViewModelPagingTests.Fixture;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryDialogsTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task TitleEditorKeepsTitleOnCancelAndClearsItOnEmptyConfirmation()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var record = fixture.Records[0];
        var dialogs = fixture.ViewModel.CreateDialogs(fixture.ConfirmationDialog.Object, () => { });
        await fixture.ViewModel.SetTitleAsync(record.Key, "Title");
        await dialogs.EditTitleAsync(record, (_, _) => Task.FromResult<string?>(null));
        Assert.AreEqual("Title", (await fixture.ReadStoredRecordAsync(record)).Title);
        await dialogs.EditTitleAsync(record, (_, _) => Task.FromResult<string?>(string.Empty));
        Assert.AreEqual(string.Empty, (await fixture.ReadStoredRecordAsync(record)).Title);
    }

    [TestMethod]
    public async Task PendingEditorBlocksOtherPromptsAndRestoresFocusAfterFailure()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var focusCount = 0;
        var dialogs = fixture.ViewModel.CreateDialogs(fixture.ConfirmationDialog.Object, () => focusCount++);
        var record = fixture.Records[0];
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var edit = dialogs.EditTitleAsync(record, (_, _) => pending.Task);
        await dialogs.DeleteTagAsync("Work");
        fixture.ConfirmationDialog.Verify(
            dialog => dialog.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.AreEqual(0, focusCount);

        pending.SetException(new InvalidOperationException("Editor failed"));
        await edit;
        fixture.ConfirmationDialog.Verify(dialog => dialog.ShowMessageAsync(record.TitleActionText, "Editor failed"), Times.Once);
        Assert.AreEqual(1, focusCount);
        await dialogs.EditTitleAsync(record, (_, _) => Task.FromResult<string?>("Recovered"));
        Assert.AreEqual("Recovered", (await fixture.ReadStoredRecordAsync(record)).Title);
    }

    [TestMethod]
    public async Task BatchTagEditorAppliesMixedTagToTheOriginalSelection()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.AddTagsAsync();
        await fixture.LoadAsync();
        var history = fixture.ViewModel;
        var dialogs = history.CreateDialogs(fixture.ConfirmationDialog.Object, () => { });
        var first = fixture.Records[0];
        var second = fixture.Records[1];
        var other = fixture.Records[2];
        history.EnterMultiSelect(first);
        history.EnterMultiSelect(second);
        bool? initial = false;
        await dialogs.EditTagsAsync(async (editor, save) =>
        {
            var choice = editor.Choices.Single(item => item.Name == "Blue");
            initial = choice.IsChecked;
            choice.IsChecked = true;
            history.ExitMultiSelect();
            history.SelectSingleRecord(other);
            await save();
        }, focusSearch: false);

        Assert.IsNull(initial);
        CollectionAssert.Contains((await fixture.ReadStoredRecordAsync(second)).Tags!, "Blue");
        CollectionAssert.DoesNotContain((await fixture.ReadStoredRecordAsync(other)).Tags!, "Blue");
    }

    [TestMethod]
    public async Task TagPickerStaysWithSameKeyAndClosesWhenAnotherRowIsSelected()
    {
        await using var fixture = await Fixture.CreateAsync(TestContext.CancellationTokenSource.Token);
        await fixture.LoadAsync();
        var history = fixture.ViewModel;
        var dialogs = history.CreateDialogs(fixture.ConfirmationDialog.Object, () => { });
        var first = fixture.Records[0];
        history.SelectSingleRecord(first);
        var dismissals = 0;
        var afterUpdate = -1;
        await dialogs.ShowTagPickerAsync((_, _, token) =>
        {
            using var close = token.Register(() => dismissals++);
            history.SelectedItem = new HistoryRecordVM(first.ToHistoryRecord());
            afterUpdate = dismissals;
            history.SelectSingleRecord(fixture.Records[1]);
            return Task.CompletedTask;
        });
        Assert.AreEqual(0, afterUpdate);
        Assert.AreEqual(1, dismissals);
    }
}
