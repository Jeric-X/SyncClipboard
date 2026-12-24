using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services;

public sealed class StorageQuotaService(ServerDbContext db, ServerSettingsStore store)
{
    private const string Section = "storageQuota";
    private static readonly InstanceQuota DefaultQuota = new(20L << 30, new(2L << 30, 10_000));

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
        var overrides = await (from user in db.Users
                               where user.UserId == userId
                               join quota in db.UserStorageQuotas on user.UserId equals quota.UserId into quotas
                               from quota in quotas.DefaultIfEmpty()
                               select new UserQuotaOverrides(quota.StorageBytes, quota.HistoryCount))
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
            INSERT INTO UserStorageQuotas (UserId, StorageBytes, HistoryCount)
            SELECT UserId, {overrides.StorageBytes}, {overrides.HistoryCount} FROM Users WHERE UserId = {userId}
            ON CONFLICT(UserId) DO UPDATE SET StorageBytes = excluded.StorageBytes, HistoryCount = excluded.HistoryCount
            """, token);
        return updated == 1;
    }
}
