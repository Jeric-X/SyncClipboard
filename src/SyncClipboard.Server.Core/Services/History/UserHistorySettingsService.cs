using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services.History;

public sealed class UserHistorySettingsService(ServerDbContext db)
{
    public Task<UserHistorySettings?> GetAsync(string userId, CancellationToken token) =>
        db.UserHistorySettings.Where(row => row.UserId == userId)
            .Select(row => new UserHistorySettings
            {
                MaxSavedHistoryCount = row.MaxSavedHistoryCount,
                HistoryRetentionMinutes = row.HistoryRetentionMinutes,
                ProtectTaggedRecords = row.ProtectTaggedRecords,
                ProtectTitledRecords = row.ProtectTitledRecords
            })
            .SingleOrDefaultAsync(token);

    public async Task<bool> SaveAsync(string userId, UserHistorySettings settings, CancellationToken token)
    {
        var updated = await db.UserHistorySettings.Where(row => row.UserId == userId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.MaxSavedHistoryCount, settings.MaxSavedHistoryCount)
                .SetProperty(row => row.HistoryRetentionMinutes, settings.HistoryRetentionMinutes)
                .SetProperty(row => row.ProtectTaggedRecords, settings.ProtectTaggedRecords)
                .SetProperty(row => row.ProtectTitledRecords, settings.ProtectTitledRecords), token);
        return updated == 1;
    }
}
