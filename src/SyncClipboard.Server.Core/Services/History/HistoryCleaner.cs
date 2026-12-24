namespace SyncClipboard.Server.Core.Services.History;

internal sealed class HistoryCleaner(IServiceScopeFactory scopes, ILogger<HistoryCleaner> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RunAsync(TimeSpan.FromHours(12), "deleted records",
            (service, token) => service.RemoveOutOfDateDeletedRecords(token), stoppingToken),
        RunAsync(TimeSpan.FromMinutes(10), "retention policies",
            (service, token) => service.ApplyRetentionPoliciesAsync(token), stoppingToken),
        RunAsync(TimeSpan.FromHours(12), "orphaned folders",
            (service, token) => service.CleanOrphanedFolders(token), stoppingToken));

    private async Task RunAsync(TimeSpan interval, string operation,
        Func<HistoryService, CancellationToken, Task> clean, CancellationToken stoppingToken)
    {
        // SQLite can complete synchronously. Let all three loops start independently.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<HistoryService>();
                await clean(service, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "History cleanup failed for {Operation}.", operation);
            }

            await Task.Delay(interval, stoppingToken);
        }
    }
}
