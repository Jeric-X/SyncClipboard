using SyncClipboard.Core.Interfaces;

namespace SyncClipboard.Core.ViewModels;

internal sealed class HistoryOperationRunner(ILogger logger)
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

    public Task RunAsync(string operationName, Func<CancellationToken, Task> operation, CancellationToken externalToken = default) =>
        RunAsync(operationName, async token =>
        {
            await operation(token);
            return true;
        }, false, externalToken);

    public async Task<T> RunAsync<T>(
        string operationName,
        Func<CancellationToken, Task<T>> operation,
        T canceledResult,
        CancellationToken externalToken = default)
    {
        using var cancellation = externalToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
            : new CancellationTokenSource();
        cancellation.CancelAfter(OperationTimeout);

        try
        {
            return await operation(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            var reason = externalToken.IsCancellationRequested
                ? "was canceled"
                : $"timed out after {OperationTimeout.TotalSeconds:0} seconds";
            await logger.WriteAsync($"History operation '{operationName}' {reason}.");
            return canceledResult;
        }
    }
}
