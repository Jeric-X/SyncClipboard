using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Server.Core.Services.History;

internal sealed class HistoryQuotaException(string code, Exception? inner = null) : Exception(code, inner)
{
    public string Code { get; } = code;

    public ObjectResult ToResult()
    {
        var unavailable = Code == "storage_unavailable";
        var problem = new ProblemDetails
        {
            Status = unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status507InsufficientStorage,
            Title = unavailable ? "Storage usage unavailable" : "Storage quota exceeded",
            Extensions = { ["code"] = Code }
        };
        return new ObjectResult(problem) { StatusCode = problem.Status };
    }
}

internal sealed class HistoryStorageUsage(ServerDbContext db, ILogger? logger, StorageQuotaService? quotas)
{
    // The caller serializes writes for this user. Other users can observe the same instance balance.
    public async Task CheckAsync(string userId, bool addsRecord, long delta, CancellationToken token)
    {
        if (quotas is null || (!addsRecord && delta <= 0))
            return;

        try
        {
            var quota = await quotas.GetUserAsync(userId, token) ?? throw new HistoryQuotaException("storage_unavailable");
            var limits = quota.EffectiveLimits;
            if (addsRecord)
                await CheckHistoryCountAsync(userId, limits.HistoryCount, token);
            if (delta > 0)
                await CheckStorageGrowthAsync(quotas, quota, limits.StorageBytes, delta, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Data.Common.DbException or OverflowException)
        {
            throw new HistoryQuotaException("storage_unavailable", ex);
        }
    }

    private async Task CheckHistoryCountAsync(string userId, int limit, CancellationToken token)
    {
        if (limit <= 0)
            return;

        var count = await db.HistoryRecords.LongCountAsync(r => r.UserId == userId && !r.IsDeleted, token);
        if (count >= limit)
            throw new HistoryQuotaException("history_limit_exceeded");
    }

    private static async Task CheckStorageGrowthAsync(
        StorageQuotaService service, UserQuota quota, long userLimit, long delta, CancellationToken token)
    {
        var used = quota.UsedBytes ?? throw new HistoryQuotaException("storage_unavailable");
        // Missing instance usage takes precedence over either capacity error.
        var total = quota.InstanceBytes > 0 ? await service.GetInstanceUsedBytesAsync(token) : 0;
        if (userLimit > 0 && used > userLimit - delta)
            throw new HistoryQuotaException("user_quota_exceeded");
        if (quota.InstanceBytes > 0 && total > quota.InstanceBytes - delta)
            throw new HistoryQuotaException("instance_quota_exceeded");
    }

    public async Task CheckUploadAsync(
        string userId, Profile profile, string directory, string? path, bool addsRecord, CancellationToken token)
    {
        long delta = 0;
        if (path is not null)
        {
            var target = new FileInfo(Path.Combine(directory, Path.GetFileName(path)));
            try
            {
                // Only the matching file is overwritten. Other files in the record directory still count.
                delta = new FileInfo(path).Length - (target.Exists ? target.Length : 0);
                if (profile is GroupProfile { PendingExtractionDirectory: { } extraction })
                {
                    var extracted = HistoryDirectoryScanner.Measure(extraction, logger, token)
                        ?? throw new HistoryQuotaException("storage_unavailable");
                    delta = checked(delta + extracted);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
            {
                throw new HistoryQuotaException("storage_unavailable", ex);
            }
        }
        else if (profile is TextProfile { HasTransferData: true } text)
        {
            // Locally constructed long text is persisted as UTF-8 without a BOM.
            delta = System.Text.Encoding.UTF8.GetByteCount(await text.ReadFullText(token));
        }

        await CheckAsync(userId, addsRecord, delta, token);
        token.ThrowIfCancellationRequested();
    }

    // HistoryService serializes file changes. Readers can keep using the last committed total.
    public IDisposable? Track(string userId, string directory, CancellationToken token)
    {
        var before = HistoryDirectoryScanner.Measure(directory, logger, token);
        if (before is null)
            return null;

        return new ScopeGuard(() =>
        {
            // Cancellation can leave files in the history directory.
            var after = HistoryDirectoryScanner.Measure(directory, logger, CancellationToken.None);
            if (after is null || after == before)
                return;

            // A reused directory may contain uncharged files from before account creation.
            var delta = after.Value - before.Value;
            db.UserStorageQuotas.Where(q => q.UserId == userId)
                .ExecuteUpdate(update => update.SetProperty(q => q.UsedBytes,
                    q => q.UsedBytes + delta < 0 ? 0L : q.UsedBytes + delta));
        });
    }
}
