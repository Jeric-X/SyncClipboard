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
    // Chunks share committed usage only. Pending totals can change between reads.
    private sealed record Balance(string UserId, string? Directory, long Version, UserQuota Quota, long InstanceUsed)
    {
        public (long User, long Instance) Remaining(UploadReservations pending)
        {
            var used = Quota.UsedBytes ?? throw new HistoryQuotaException("storage_unavailable");
            return (
                RemainingBytes(Quota.EffectiveLimits.StorageBytes, used, pending.UserBytes(UserId)),
                RemainingBytes(Quota.InstanceBytes, InstanceUsed, pending.TotalBytes));
        }

        private static long RemainingBytes(long limit, long used, long pending) =>
            limit > 0 ? limit - checked(used + pending) : long.MaxValue;
    }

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
        var checkBytes = delta > 0;
        if (quotas is null || (!addsRecord && !checkBytes))
            return;

        var pending = quotas.Reservations;
        using var guard = checkBytes ? await pending.EnterAsync(token) : null;
        var available = await GetRemainingAsync(userId, addsRecord, checkBytes, reserve, token);
        if (!checkBytes)
            return;

        if (staged is null)
            CheckGrowth(delta, available);
        else
            CheckAndReserveStagedGrowth(pending, userId, staged, moving, delta, available, reserveGrowth: reserve is null);

        if (reserve is not null)
            pending.Set(userId, reserve, checked(pending.Reserved(userId, reserve) + delta));
    }

    private static void CheckAndReserveStagedGrowth(UploadReservations pending, string userId, string staged,
        long moving, long delta, (long User, long Instance) available, bool reserveGrowth)
    {
        // Only bytes moving from this upload count towards the credit.
        var stagedBytes = pending.Reserved(userId, staged);
        var credit = Math.Min(moving, stagedBytes);
        var growth = delta - credit;
        CheckGrowth(growth, available);

        // Reserve extra extraction once, when committing the staged upload to history.
        if (reserveGrowth && credit > 0 && growth > 0)
            pending.Set(userId, staged, checked(stagedBytes + growth));
    }

    private static void CheckGrowth(long growth, (long User, long Instance) available)
    {
        if (growth > available.User)
            throw new HistoryQuotaException("user_quota_exceeded");
        if (growth > available.Instance)
            throw new HistoryQuotaException("instance_quota_exceeded");
    }

    public async Task<(long Bytes, string Code)> GetExtractionLimitAsync(string userId, CancellationToken token)
    {
        // Concurrent extractions may use the same snapshot. Recheck actual growth before committing.
        using var guard = await quotas!.Reservations.EnterAsync(token);
        var available = await GetRemainingAsync(userId, false, true, null, token);
        return available.User <= available.Instance
            ? (Math.Max(0, available.User), "user_quota_exceeded")
            : (Math.Max(0, available.Instance), "instance_quota_exceeded");
    }

    private async Task<(long User, long Instance)> GetRemainingAsync(
        string userId, bool addsRecord, bool checkBytes, string? reserve, CancellationToken token)
    {
        try
        {
            var balance = await GetCommittedBalanceAsync(userId, addsRecord, checkBytes, reserve, token);
            return balance?.Remaining(quotas!.Reservations) ?? default;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Data.Common.DbException or OverflowException)
        {
            throw new HistoryQuotaException("storage_unavailable", ex);
        }
    }

    private async ValueTask<Balance?> GetCommittedBalanceAsync(
        string userId, bool addsRecord, bool checkBytes, string? reserve, CancellationToken token)
    {
        var pending = quotas!.Reservations;
        var cached = GetCachedBalance(userId, reserve, pending.BalanceVersion);
        var quota = cached?.Quota ?? await quotas.GetUserAsync(userId, token)
            ?? throw new HistoryQuotaException("storage_unavailable");
        if (addsRecord)
            await CheckHistoryCountAsync(userId, quota.EffectiveLimits.HistoryCount, token);
        if (!checkBytes)
            return null;

        var instanceLimited = quota.InstanceBytes > 0;
        quotas.EnsurePendingUsage(userId, instanceLimited, token);
        if (cached is not null)
            return cached;

        var total = instanceLimited ? await quotas.GetInstanceUsedBytesAsync(token) : 0;
        var balance = new Balance(userId, reserve, pending.BalanceVersion, quota, total);
        if (reserve is not null)
            _balance = balance;
        return balance;
    }

    private Balance? GetCachedBalance(string userId, string? directory, long version) =>
        _balance is { } balance && balance.UserId == userId && balance.Directory == directory && balance.Version == version
            ? balance : null;

    private async Task CheckHistoryCountAsync(string userId, int limit, CancellationToken token)
    {
        if (limit <= 0)
            return;

        var count = await db.HistoryRecords.LongCountAsync(r => r.UserId == userId && !r.IsDeleted, token);
        if (count >= limit)
            throw new HistoryQuotaException("history_limit_exceeded");
    }

    public async Task CheckUploadAsync(
        string userId, Profile profile, string directory, string? path, long extractedBytes, bool addsRecord, CancellationToken token)
    {
        long delta = 0;
        long moving = 0;
        if (path is not null)
        {
            var target = new FileInfo(Path.Combine(directory, Path.GetFileName(path)));
            try
            {
                // Only the matching file is overwritten. Other files in the record directory still count.
                moving = checked(new FileInfo(path).Length + extractedBytes);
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
