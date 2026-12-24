using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services;

public sealed class StorageQuotaService(ServerDbContext db)
{
    private const long MaxSafeInteger = (1L << 53) - 1;
    private IQueryable<StorageQuotaEntity> Instance => db.StorageQuotas.Where(row => row.Id == StorageQuotaEntity.InstanceId);

    public Task<InstanceQuota> GetInstanceAsync(CancellationToken token) =>
        Instance.Select(row => new InstanceQuota(row.InstanceBytes,
            new UserQuotaLimits(row.DefaultStorageBytes, row.DefaultHistoryCount))).SingleAsync(token);

    public Task<UserQuota?> GetUserAsync(string userId, CancellationToken token) =>
        (from user in db.Users
         where user.UserId == userId
         from quota in Instance
         select new UserQuota(quota.InstanceBytes,
             new UserQuotaOverrides(user.QuotaStorageBytes, user.QuotaHistoryCount),
             new UserQuotaLimits(user.QuotaStorageBytes ?? quota.DefaultStorageBytes,
                 user.QuotaHistoryCount ?? quota.DefaultHistoryCount)))
        .SingleOrDefaultAsync(token);

    public async Task SaveInstanceAsync(InstanceQuota quota, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(quota.Defaults);
        ValidateBytes(quota.InstanceBytes);
        ValidateBytes(quota.Defaults.StorageBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(quota.Defaults.HistoryCount);

        var updated = await Instance.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.InstanceBytes, quota.InstanceBytes)
            .SetProperty(row => row.DefaultStorageBytes, quota.Defaults.StorageBytes)
            .SetProperty(row => row.DefaultHistoryCount, quota.Defaults.HistoryCount), token);
        if (updated != 1)
            throw new InvalidOperationException("Missing instance quota settings.");
    }

    public async Task<bool> SaveOverridesAsync(string userId, UserQuotaOverrides overrides, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        ValidateBytes(overrides.StorageBytes);
        if (overrides.HistoryCount is < 0)
            throw new ArgumentOutOfRangeException(nameof(overrides));

        var updated = await db.Users.Where(user => user.UserId == userId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.QuotaStorageBytes, overrides.StorageBytes)
                .SetProperty(user => user.QuotaHistoryCount, overrides.HistoryCount), token);
        return updated == 1;
    }

    private static void ValidateBytes(long? bytes)
    {
        if (bytes is < 0 or > MaxSafeInteger)
            throw new ArgumentOutOfRangeException(nameof(bytes));
    }
}
