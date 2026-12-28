using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;
using System.Buffers;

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
    private sealed record Balance(string UserId, string Directory, long Version, UserQuota Quota, long InstanceUsed);
    private Balance? _balance;

    internal static async Task CopyAsync(HistoryStorageUsage? usage, string userId, string path,
        Stream source, Stream destination, CancellationToken token)
    {
        if (usage is null)
        {
            await source.CopyToAsync(destination, token);
            return;
        }

        var directory = Path.GetDirectoryName(path)!;
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, token)) > 0)
            {
                await usage.CheckAsync(userId, false, read, token, reserve: directory);
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task CheckAsync(string userId, bool addsRecord, long delta, CancellationToken token,
        string? reserve = null, string? staged = null, long moving = 0)
    {
        if (quotas is null || (!addsRecord && delta <= 0))
            return;

        try
        {
            var pending = quotas.Reservations;
            using var guard = delta > 0 ? await pending.EnterAsync(token) : null;
            // All chunks and ZIP entries of one upload share a committed balance, never a pending total.
            var cached = _balance is { } previous && previous.UserId == userId && previous.Directory == reserve
                && previous.Version == pending.BalanceVersion ? previous : null;
            var quota = cached?.Quota ?? await quotas.GetUserAsync(userId, token)
                ?? throw new HistoryQuotaException("storage_unavailable");
            if (addsRecord)
                await CheckHistoryCountAsync(userId, quota.EffectiveLimits.HistoryCount, token);
            if (delta <= 0)
                return;

            quotas.EnsurePendingUsage(userId, quota.InstanceBytes > 0, token);
            var total = quota.InstanceBytes > 0 ? cached?.InstanceUsed ?? await quotas.GetInstanceUsedBytesAsync(token) : 0;
            if (reserve is not null && cached is null)
                _balance = new(userId, reserve, pending.BalanceVersion, quota, total);

            // Only the bytes being moved leave staging. Other pending copies still count.
            var credit = staged is null ? 0 : Math.Min(moving, pending.Reserved(userId, staged));
            CheckStorageGrowth(pending, quota, userId, total, delta - credit);
            if (reserve is not null)
                pending.Set(userId, reserve, checked(pending.Reserved(userId, reserve) + delta));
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

    private static void CheckStorageGrowth(
        UploadReservations pending, UserQuota quota, string userId, long total, long delta)
    {
        var used = quota.UsedBytes ?? throw new HistoryQuotaException("storage_unavailable");
        var userLimit = quota.EffectiveLimits.StorageBytes;
        if (userLimit > 0 && checked(used + pending.UserBytes(userId) + delta) > userLimit)
            throw new HistoryQuotaException("user_quota_exceeded");
        if (quota.InstanceBytes > 0 && checked(total + pending.TotalBytes + delta) > quota.InstanceBytes)
            throw new HistoryQuotaException("instance_quota_exceeded");
    }

    public async Task CheckUploadAsync(
        string userId, Profile profile, string directory, string? path, bool addsRecord, CancellationToken token)
    {
        long delta = 0;
        long moving = 0;
        if (path is not null)
        {
            var target = new FileInfo(Path.Combine(directory, Path.GetFileName(path)));
            try
            {
                // Only the matching file is overwritten. Other files in the record directory still count.
                moving = new FileInfo(path).Length;
                if (profile is GroupProfile { PendingExtractionDirectory: { } extraction })
                {
                    var extracted = HistoryDirectoryScanner.Measure(extraction, logger, token)
                        ?? throw new HistoryQuotaException("storage_unavailable");
                    moving = checked(moving + extracted);
                }
                delta = moving - (target.Exists ? target.Length : 0);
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

        await CheckAsync(userId, addsRecord, delta, token, reserve: path is null ? directory : null,
            staged: Path.GetDirectoryName(path), moving: moving);
        token.ThrowIfCancellationRequested();
    }

    // HistoryService serializes file changes. Readers can keep using the last committed total.
    public IDisposable Track(string userId, string directory, CancellationToken token, string? stagingPath = null)
    {
        var before = HistoryDirectoryScanner.Measure(directory, logger, token);

        return new ScopeGuard(() =>
        {
            // Cancellation can leave files in the history directory.
            var after = HistoryDirectoryScanner.Measure(directory, logger, CancellationToken.None);
            // The attachment moves last. Keep unmoved bytes reserved until the upload owner deletes them.
            using var guard = quotas?.Reservations.Enter();
            var staged = Path.GetDirectoryName(stagingPath);
            if (staged is null || !File.Exists(stagingPath))
                quotas?.Reservations.Set(userId, staged ?? directory, 0);
            else if (quotas is not null && after > before)
            {
                // A group can move its extracted files before the archive move fails.
                var moved = after.Value - before.Value;
                var reserved = quotas.Reservations.Reserved(userId, staged);
                quotas.Reservations.Set(userId, staged, Math.Max(0, reserved - moved));
            }
            if (before is null || after is null || after == before)
                return;

            // A reused directory may contain uncharged files from before account creation.
            var delta = after.Value - before.Value;
            quotas?.Reservations.InvalidateBalance();
            db.UserStorageQuotas.Where(q => q.UserId == userId)
                .ExecuteUpdate(update => update.SetProperty(q => q.UsedBytes,
                    q => q.UsedBytes + delta < 0 ? 0L : q.UsedBytes + delta));
        });
    }
}
