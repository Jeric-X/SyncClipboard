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
        var feedToken = lifetime.Token;
        if (includeActive)
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token, feedToken);
            List<TransferTask> snapshot;
            await queue.ActiveTaskAddMutex.WaitAsync(startup.Token);
            try
            {
                startup.Token.ThrowIfCancellationRequested();
                queue.TaskStatusChanged += Enqueue;
                // Resume off the UI thread so each row gets its own dispatcher turn, just like live updates.
                snapshot = await queue.GetAllActiveTasks(startup.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
            finally
            {
                queue.ActiveTaskAddMutex.Release();
            }

            // Keep loading until existing transfers are visible. Live changes wait in the channel.
            foreach (var task in snapshot)
                await DispatchAsync(task, startup.Token);
        }
        else
        {
            queue.TaskStatusChanged += Enqueue;
        }

        _ = Task.Run(() => ConsumeAsync(feedToken), CancellationToken.None);
    }

    private void Enqueue(object? sender, TransferTask task) => updates.Writer.TryWrite(task);

    private async Task ConsumeAsync(CancellationToken token)
    {
        try
        {
            await foreach (var task in updates.Reader.ReadAllAsync(token))
                await DispatchAsync(task, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task DispatchAsync(TransferTask task, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await dispatcher.RunOnMainThreadAsync(async () =>
            {
                token.ThrowIfCancellationRequested();
                var current = queue.GetTaskByProfileId(task.ProfileId, task.Type);
                if (current is null || ReferenceEquals(current, task))
                    await apply(task, token);
            });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            await logger.WriteAsync("Failed to apply history transfer update:", ex.ToString());
        }
    }

    public void Dispose()
    {
        queue.TaskStatusChanged -= Enqueue;
        updates.Writer.TryComplete();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
