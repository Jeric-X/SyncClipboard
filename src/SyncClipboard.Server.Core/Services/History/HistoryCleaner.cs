using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services.History;

internal sealed class HistoryCleaner(IServiceScopeFactory scopes, ILogger<HistoryCleaner> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RunAsync(TimeSpan.FromHours(12), "deleted records", RemoveOutOfDateDeletedRecordsAsync, stoppingToken),
        RunAsync(TimeSpan.FromMinutes(10), "retention policies", ApplyRetentionPoliciesAsync, stoppingToken),
        RunAsync(TimeSpan.FromHours(12), "orphaned folders", CleanOrphanedFoldersAsync, stoppingToken));

    internal Task RemoveOutOfDateDeletedRecordsAsync(CancellationToken token) =>
        ForEachUserAsync((service, id, ct) => service.RemoveOutOfDateDeletedRecords(id, ct), token);

    internal Task ApplyRetentionPoliciesAsync(CancellationToken token) =>
        ForEachUserAsync((service, id, ct) => service.ApplyRetentionPolicyAsync(id, ct), token);

    internal Task CleanOrphanedFoldersAsync(CancellationToken token) =>
        ForEachUserAsync((service, id, ct) => service.CleanOrphanedFolders(id, ct), token);

    private async Task ForEachUserAsync(Func<HistoryService, string, CancellationToken, Task> clean, CancellationToken token)
    {
        List<string> users;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            users = await db.UserHistorySettings.Select(row => row.UserId).ToListAsync(token);
        }

        foreach (var userId in users)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                await UserOperations.RunBackgroundAsync(services, userId,
                    ct => clean(services.GetRequiredService<HistoryService>(), userId, ct), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogError(ex, "History cleanup failed for user {UserId}.", userId);
            }
        }
    }

    private async Task RunAsync(TimeSpan interval, string operation, Func<CancellationToken, Task> clean,
        CancellationToken stoppingToken)
    {
        // SQLite can complete synchronously. Let all three loops start independently.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await clean(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "History cleanup failed for {Operation}.", operation);
            }

            await Task.Delay(interval, stoppingToken);
        }
    }
}
