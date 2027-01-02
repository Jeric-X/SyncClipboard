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
                await usage.ReserveAsync(userId, directory, read, addsRecord: false, token);
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task CheckNewRecordAsync(string userId, CancellationToken token)
    {
        if (quotas is not null)
            await GetCheckedQuotaAsync(userId, addsRecord: true, cached: null, token);
    }

    private async Task ReserveAsync(string userId, string directory, long bytes, bool addsRecord, CancellationToken token)
    {
        if (quotas is null)
            return;

        var pending = quotas.Reservations;
        using var guard = await pending.EnterAsync(token);
        var available = await GetRemainingAsync(userId, addsRecord, directory, token);
        CheckGrowth(bytes, available);
        pending.Set(userId, directory, checked(pending.Reserved(userId, directory) + bytes));
    }

    private async Task CheckStagedGrowthAsync(
        string userId, string staged, long moving, long delta, bool addsRecord, CancellationToken token)
    {
        if (quotas is null)
            return;

        var pending = quotas.Reservations;
        using var guard = await pending.EnterAsync(token);
        var available = await GetRemainingAsync(userId, addsRecord, null, token);

        // Only bytes moving from this upload count towards the credit.
        var stagedBytes = pending.Reserved(userId, staged);
        var credit = Math.Min(moving, stagedBytes);
        var growth = delta - credit;
        CheckGrowth(growth, available);

        // Reserve extra extraction once, when committing the staged upload to history.
        if (credit > 0 && growth > 0)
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
        var available = await GetRemainingAsync(userId, false, null, token);
        return available.User <= available.Instance
            ? (Math.Max(0, available.User), "user_quota_exceeded")
            : (Math.Max(0, available.Instance), "instance_quota_exceeded");
    }

    private async Task<(long User, long Instance)> GetRemainingAsync(
        string userId, bool addsRecord, string? reserve, CancellationToken token)
    {
        try
        {
            var balance = await GetCommittedBalanceAsync(userId, addsRecord, reserve, token);
            return balance.Remaining(quotas!.Reservations);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            throw new HistoryQuotaException("storage_unavailable", ex);
        }
    }

    private static bool IsStorageError(Exception ex) => ex is IOException or InvalidDataException
        or UnauthorizedAccessException or System.Data.Common.DbException or OverflowException;

    private async ValueTask<UserQuota> GetCheckedQuotaAsync(
        string userId, bool addsRecord, UserQuota? cached, CancellationToken token)
    {
        try
        {
            var quota = cached ?? await quotas!.GetUserAsync(userId, token)
                ?? throw new HistoryQuotaException("storage_unavailable");
            if (addsRecord)
                await CheckHistoryCountAsync(userId, quota.EffectiveLimits.HistoryCount, token);
            return quota;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            throw new HistoryQuotaException("storage_unavailable", ex);
        }
    }

    private async ValueTask<Balance> GetCommittedBalanceAsync(
        string userId, bool addsRecord, string? reserve, CancellationToken token)
    {
        var pending = quotas!.Reservations;
        var cached = GetCachedBalance(userId, reserve, pending.BalanceVersion);
        var quota = await GetCheckedQuotaAsync(userId, addsRecord, cached?.Quota, token);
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
        string userId, Profile? profile, string directory, string? path, long extractedBytes, bool addsRecord, CancellationToken token)
    {
        long moving = 0;
        long delta = 0;
        if (path is not null)
            (moving, delta) = MeasureStagedGrowth(directory, path, extractedBytes);
        else if (profile is TextProfile { HasTransferData: true } text)
        {
            // Locally constructed long text is persisted as UTF-8 without a BOM.
            delta = System.Text.Encoding.UTF8.GetByteCount(await text.ReadFullText(token));
        }

        if (delta <= 0)
        {
            if (addsRecord)
                await CheckNewRecordAsync(userId, token);
        }
        else if (Path.GetDirectoryName(path) is { } staged)
            await CheckStagedGrowthAsync(userId, staged, moving, delta, addsRecord, token);
        else
            await ReserveAsync(userId, directory, delta, addsRecord, token);

        token.ThrowIfCancellationRequested();
    }

    private static (long Moving, long Delta) MeasureStagedGrowth(string directory, string path, long extractedBytes)
    {
        var target = new FileInfo(Path.Combine(directory, Path.GetFileName(path)));
        try
        {
            // Only the matching file is overwritten. Other files in the record directory still count.
            var moving = checked(new FileInfo(path).Length + extractedBytes);
            return (moving, moving - (target.Exists ? target.Length : 0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            throw new HistoryQuotaException("storage_unavailable", ex);
        }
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
