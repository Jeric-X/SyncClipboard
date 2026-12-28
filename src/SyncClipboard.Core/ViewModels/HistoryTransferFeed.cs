using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Utilities.History;
using System.Threading.Channels;

namespace SyncClipboard.Core.ViewModels;

/// <summary>Serializes transfer updates for a single history query, including its initial snapshot.</summary>
internal sealed class HistoryTransferFeed(HistoryTransferQueue queue, IThreadDispatcher dispatcher,
    Func<TransferTask, CancellationToken, Task> apply, ILogger logger) : IDisposable
{
    private readonly Channel<TransferTask> updates = Channel.CreateUnbounded<TransferTask>();
    private readonly CancellationTokenSource lifetime = new();

    public async Task StartAsync(bool includeActive, CancellationToken token)
    {
        if (includeActive)
        {
            await queue.ActiveTaskAddMutex.WaitAsync(token);
            try
            {
                // Queue notifications during the snapshot but start displaying them only afterwards.
                queue.TaskStatusChanged += Enqueue;
                foreach (var task in await queue.GetAllActiveTasks(token))
                    updates.Writer.TryWrite(task);
            }
            finally
            {
                queue.ActiveTaskAddMutex.Release();
            }
        }
        else
        {
            queue.TaskStatusChanged += Enqueue;
        }

        var feedToken = lifetime.Token;
        _ = Task.Run(() => ConsumeAsync(feedToken), CancellationToken.None);
    }

    private void Enqueue(object? sender, TransferTask task) => updates.Writer.TryWrite(task);

    private async Task ConsumeAsync(CancellationToken token)
    {
        try
        {
            await foreach (var task in updates.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await DispatchAsync(task, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    await logger.WriteAsync("Failed to apply history transfer update:", ex.ToString());
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal Task DispatchAsync(TransferTask task, CancellationToken token) =>
        dispatcher.RunOnMainThreadAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            var current = queue.GetTaskByProfileId(task.ProfileId, task.Type);
            if (current is null || ReferenceEquals(current, task))
                await apply(task, token);
        });

    public void Dispose()
    {
        queue.TaskStatusChanged -= Enqueue;
        updates.Writer.TryComplete();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
