namespace SyncClipboard.Server.Core.Services.History;

class HistoryCleaner(IServiceProvider serviceProvider, ILogger<HistoryCleaner> logger) : IHostedService
{
    private readonly CancellationTokenSource _cts = new();
    public Task StartAsync(CancellationToken _)
    {
        CleanDeletedHistoryTask();
        ApplyRetentionPoliciesTask();
        CleanOrphanedFoldersTask();

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts.Cancel();
        return Task.CompletedTask;
    }

    private void ApplyRetentionPoliciesTask()
    {
        Task.Factory.StartNew(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var scope = serviceProvider.CreateScope();
                    var historyService = scope.ServiceProvider.GetRequiredService<HistoryService>();
                    await historyService.ApplyRetentionPoliciesAsync(_cts.Token);
                }
                catch (Exception ex) when (!_cts.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error occurred when cleaning history records.");
                }

                await Task.Delay(TimeSpan.FromMinutes(10), _cts.Token);
            }
        }, TaskCreationOptions.LongRunning);
    }

    private void CleanDeletedHistoryTask()
    {
        Task.Factory.StartNew(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var scope = serviceProvider.CreateScope();
                    var historyService = scope.ServiceProvider.GetRequiredService<HistoryService>();
                    await historyService.RemoveOutOfDateDeletedRecords(_cts.Token);
                }
                catch (Exception ex) when (!_cts.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error occurred when cleaning history records.");
                }

                await Task.Delay(TimeSpan.FromHours(12), _cts.Token);
            }
        }, TaskCreationOptions.LongRunning);
    }

    private void CleanOrphanedFoldersTask()
    {
        Task.Factory.StartNew(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var scope = serviceProvider.CreateScope();
                    var historyService = scope.ServiceProvider.GetRequiredService<HistoryService>();
                    await historyService.CleanOrphanedFolders(_cts.Token);
                }
                catch (Exception ex) when (!_cts.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error occurred when cleaning orphaned folders.");
                }

                await Task.Delay(TimeSpan.FromHours(12), _cts.Token);
            }
        }, TaskCreationOptions.LongRunning);
    }
}