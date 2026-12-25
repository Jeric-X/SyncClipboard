using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services;

internal sealed class UserDeletingException : Exception;

public sealed class StorageQuotaService(ServerDbContext db, ServerSettingsStore store)
{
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

    internal void InitializeUsage(HistoryService history, CancellationToken token)
    {
        var missing = UserQuotas.Where(q => q.UsedBytes == null).Select(q => q.UserId).ToList();
        foreach (var userId in missing)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var bytes = history.MeasureHistoryFileBytes(userId, token);
                if (bytes.HasValue)
                    db.Database.ExecuteSql(UpsertUsage(userId, bytes.Value, overwrite: false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                && db.Users.Any(u => u.UserId == userId && u.State == UserState.Deleting))
            {
                // Missing usage remains unavailable. Do not prevent the deletion worker from starting.
            }
        }
    }

    internal Task<UserState?> GetStateAsync(string userId, CancellationToken token) =>
        db.Users.Where(u => u.UserId == userId).Select(u => (UserState?)u.State).SingleOrDefaultAsync(token);

    internal async Task<long?> RecalculateUsageAsync(HistoryService history, string userId, CancellationToken token)
    {
        var state = await GetStateAsync(userId, token);
        if (state is null)
            return null;
        if (state == UserState.Deleting)
            throw new UserDeletingException();

        // Manual scans may overlap file changes. A later scan can correct any concurrent deltas.
        var bytes = history.MeasureHistoryFileBytes(userId, token) ?? throw new IOException("History usage is unavailable.");
        token.ThrowIfCancellationRequested();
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

    public Task SaveInstanceAsync(InstanceQuota quota, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(quota);
        quota.Validate();
        return store.SaveAsync(Section, quota, token);
    }

    public async Task<UserQuota?> GetUserAsync(string userId, CancellationToken token)
    {
        var overrides = await UserQuotas.Where(q => q.UserId == userId)
            .Select(q => new UserQuotaOverrides(q.MaxStorageBytes, q.MaxHistoryCount))
            .SingleOrDefaultAsync(token);
        if (overrides is null)
            return null;

        var settings = await GetInstanceAsync(token);
        return new UserQuota(settings.InstanceBytes, overrides, new UserQuotaLimits(
            overrides.StorageBytes ?? settings.Defaults.StorageBytes,
            overrides.HistoryCount ?? settings.Defaults.HistoryCount));
    }

    public async Task<bool> SaveOverridesAsync(string userId, UserQuotaOverrides overrides, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        InstanceQuota.ValidateBytes(overrides.StorageBytes);
        if (overrides.HistoryCount is < 0)
            throw new ArgumentOutOfRangeException(nameof(overrides));

        // Check the account and replace both fields in one statement, including the first override.
        var updated = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO UserStorageQuotas (UserId, MaxStorageBytes, MaxHistoryCount)
            SELECT UserId, {overrides.StorageBytes}, {overrides.HistoryCount} FROM Users
            WHERE UserId = {userId} AND State <> 'Deleting'
            ON CONFLICT(UserId) DO UPDATE SET
                MaxStorageBytes = excluded.MaxStorageBytes,
                MaxHistoryCount = excluded.MaxHistoryCount
            """, token);
        if (updated == 0 && await db.Users.AnyAsync(u => u.UserId == userId && u.State == UserState.Deleting, token))
            throw new UserDeletingException();

        return updated == 1;
    }
}
