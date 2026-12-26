using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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

internal sealed class HistoryStorageUsage(
    ServerDbContext db, IProfileEnv env, ILogger? logger, StorageQuotaService? quotas)
{
    public long? MeasureUser(string userId, CancellationToken token) => Measure(env.GetUserHistoryDir(userId), token);

    // The caller serializes writes for this user. Other users can observe the same instance balance.
    public async Task CheckAsync(string userId, bool addsRecord, long delta, CancellationToken token)
    {
        if (quotas is null || (!addsRecord && delta <= 0))
            return;

        try
        {
            var quota = await quotas.GetUserAsync(userId, token) ?? throw new HistoryQuotaException("storage_unavailable");
            var limits = quota.EffectiveLimits;
            if (addsRecord && limits.HistoryCount > 0)
            {
                var count = await db.HistoryRecords.LongCountAsync(r => r.UserId == userId && !r.IsDeleted, token);
                if (count >= limits.HistoryCount)
                    throw new HistoryQuotaException("history_limit_exceeded");
            }

            if (delta <= 0)
                return;

            var used = await quotas.GetUserUsedBytesAsync(userId, token)
                ?? throw new HistoryQuotaException("storage_unavailable");

            var total = quota.InstanceBytes > 0 ? await quotas.GetInstanceUsedBytesAsync(token) : 0;
            if (limits.StorageBytes > 0 && used > limits.StorageBytes - delta)
                throw new HistoryQuotaException("user_quota_exceeded");
            if (quota.InstanceBytes > 0 && total > quota.InstanceBytes - delta)
                throw new HistoryQuotaException("instance_quota_exceeded");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Data.Common.DbException or OverflowException)
        {
            throw new HistoryQuotaException("storage_unavailable", ex);
        }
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
                    var extracted = Measure(extraction, token) ?? throw new HistoryQuotaException("storage_unavailable");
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
        var before = Measure(directory, token);
        if (before is null)
            return null;

        return new ScopeGuard(() =>
        {
            // Cancellation can leave files in the history directory.
            var after = Measure(directory, CancellationToken.None);
            if (after is null || after == before)
                return;

            // A reused directory may contain uncharged files from before account creation.
            var delta = after.Value - before.Value;
            db.UserStorageQuotas.Where(q => q.UserId == userId)
                .ExecuteUpdate(update => update.SetProperty(q => q.UsedBytes,
                    q => q.UsedBytes + delta < 0 ? 0L : q.UsedBytes + delta));
        });
    }

    // The legacy statistics endpoint reports whatever it can read. Never persist a partial scan.
    public long Scan(string userId, CancellationToken token) =>
        Measure(env.GetUserHistoryDir(userId), token, bestEffort: true) ?? 0;

    private long? Measure(string path, CancellationToken token, bool bestEffort = false)
    {
        token.ThrowIfCancellationRequested();
        long bytes = 0;
        try
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                return 0;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                return 0;

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = bestEffort
            };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                token.ThrowIfCancellationRequested();
                bytes = checked(bytes + file.Length);
            }
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Cannot measure history directory {Path}.", path);
            return bestEffort ? bytes : null;
        }
    }
}
