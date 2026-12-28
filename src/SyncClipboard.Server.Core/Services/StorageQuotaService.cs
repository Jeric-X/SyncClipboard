using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services;

public sealed class StorageQuotaService(
    ServerDbContext db, ServerSettingsStore store, IProfileEnv env, ILogger<StorageQuotaService> logger,
    PendingUploadStore uploads)
{
    internal UploadReservations Reservations => uploads.Reservations;

    internal void EnsurePendingUsage(string userId, bool instanceLimited, CancellationToken token) =>
        uploads.EnsureMeasured(userId, instanceLimited, token);

    private const string Section = "storageQuota";
    private static readonly InstanceQuota DefaultQuota = new(20L << 30, new(2L << 30, 10_000));

    // A user can inherit all limits and have no quota row yet.
    private IQueryable<UserStorageQuotaEntity> UserQuotas =>
        from user in db.Users
        join quota in db.UserStorageQuotas on user.UserId equals quota.UserId into quotas
        from quota in quotas.DefaultIfEmpty()
        select new UserStorageQuotaEntity
        {
            UserId = user.UserId,
            MaxStorageBytes = quota.MaxStorageBytes,
            MaxHistoryCount = quota.MaxHistoryCount,
            UsedBytes = quota.UsedBytes
        };

    internal void InitializeUsage(CancellationToken token)
    {
        foreach (var id in db.Users.Where(u => u.State != UserState.Deleting && u.State != UserState.DeletionFailed)
            .Select(u => u.UserId))
            uploads.RestoreUsage(id, token);

        var missing = UserQuotas.Where(q => q.UsedBytes == null).Select(q => q.UserId).ToList();
        foreach (var userId in missing)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var bytes = HistoryDirectoryScanner.Measure(env.GetUserHistoryDir(userId), logger, token);
                if (bytes.HasValue)
                    db.Database.ExecuteSql(UpsertUsage(userId, bytes.Value, overwrite: false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && db.Users.Any(u => u.UserId == userId
                && (u.State == UserState.Deleting || u.State == UserState.DeletionFailed)))
            {
                // A failed usage repair must not prevent the deletion worker from starting.
            }
        }
    }

    internal async Task<long?> RecalculateUsageAsync(string userId, CancellationToken token)
    {
        if (!await db.Users.AnyAsync(user => user.UserId == userId, token))
            return null;

        // Manual scans may overlap file changes. A later scan can correct any concurrent deltas.
        var bytes = HistoryDirectoryScanner.Measure(env.GetUserHistoryDir(userId), logger, token)
            ?? throw new IOException("History usage is unavailable.");
        using var guard = await Reservations.EnterAsync(token);
        Reservations.InvalidateBalance();
        var updated = await db.Database.ExecuteSqlAsync(UpsertUsage(userId, bytes, overwrite: true), token);
        return updated == 1 ? bytes : null;
    }

    private static FormattableString UpsertUsage(string userId, long bytes, bool overwrite) => $"""
        INSERT INTO UserStorageQuotas (UserId, UsedBytes)
        SELECT UserId, {bytes} FROM Users WHERE UserId = {userId}
        ON CONFLICT(UserId) DO UPDATE SET UsedBytes = excluded.UsedBytes
        WHERE {overwrite} OR UserStorageQuotas.UsedBytes IS NULL
        """;

    public Task<long?> GetUserUsedBytesAsync(string userId, CancellationToken token) =>
        db.UserStorageQuotas.Where(q => q.UserId == userId).Select(q => q.UsedBytes).SingleOrDefaultAsync(token);

    public async Task<long> GetInstanceUsedBytesAsync(CancellationToken token)
    {
        var summary = await UserQuotas.GroupBy(_ => 1)
            .Select(group => new
            {
                Missing = group.Count(q => q.UsedBytes == null),
                Total = group.Sum(q => q.UsedBytes)
            })
            .SingleOrDefaultAsync(token);
        if (summary?.Missing > 0)
            throw new IOException("History usage is unavailable.");

        return summary?.Total ?? 0;
    }

    public async Task<InstanceQuota> GetInstanceAsync(CancellationToken token)
    {
        var quota = await store.GetAsync<InstanceQuota>(Section, token) ?? DefaultQuota;
        try
        {
            quota.Validate();
            return quota;
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Invalid storage quota settings.", ex);
        }
    }

    public async Task SaveInstanceAsync(InstanceQuota quota, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(quota);
        quota.Validate();
        using var guard = await Reservations.EnterAsync(token);
        Reservations.InvalidateBalance();
        await store.SaveAsync(Section, quota, token);
    }

    public async Task<UserQuota?> GetUserAsync(string userId, CancellationToken token)
    {
        var quota = await UserQuotas.SingleOrDefaultAsync(q => q.UserId == userId, token);
        if (quota is null)
            return null;

        var settings = await GetInstanceAsync(token);
        var overrides = new UserQuotaOverrides(quota.MaxStorageBytes, quota.MaxHistoryCount);
        return new UserQuota(settings.InstanceBytes, settings.Defaults, overrides, quota.UsedBytes);
    }

    public async Task<bool> SaveOverridesAsync(string userId, UserQuotaOverrides overrides, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        InstanceQuota.ValidateBytes(overrides.StorageBytes);
        if (overrides.HistoryCount is < 0)
            throw new ArgumentOutOfRangeException(nameof(overrides));

        using var guard = await Reservations.EnterAsync(token);
        Reservations.InvalidateBalance();
        // Check the account and replace both fields in one statement, including the first override.
        var updated = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO UserStorageQuotas (UserId, MaxStorageBytes, MaxHistoryCount)
            SELECT UserId, {overrides.StorageBytes}, {overrides.HistoryCount} FROM Users
            WHERE UserId = {userId} AND State NOT IN ('Deleting', 'DeletionFailed')
            ON CONFLICT(UserId) DO UPDATE SET
                MaxStorageBytes = excluded.MaxStorageBytes,
                MaxHistoryCount = excluded.MaxHistoryCount
            """, token);
        return updated == 1;
    }
}
