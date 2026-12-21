using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.CredentialChecker;

public static class ServerAccountInitializer
{
    private const string OwnerId = HistoryService.HARD_CODED_USER_ID;

    public static void Initialize(ServerDbContext db, string directory, IConfiguration configuration,
        Func<string, string?> getEnvironment, TextWriter? output = null)
    {
        // SQLite acquires the write lock before checking the owner, so only one starter generates credentials.
        using var transaction = db.Database.BeginTransaction();
        if (db.Users.Any(user => user.UserId == OwnerId))
            return;

        var initial = new StandaloneCredentials.InitialCredentials();
        var (name, password) = initial.Read(configuration, getEnvironment);
        var settings = configuration.GetSection(nameof(AppSettings)).Get<AppSettings>() ?? new AppSettings();
        db.Users.Add(new UserEntity
        {
            UserId = OwnerId,
            UserName = name,
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword(name, password),
            PasswordChangeRequired = true
        });
        db.UserHistorySettings.Add(new UserHistorySettingsEntity
        {
            UserId = OwnerId,
            MaxSavedHistoryCount = settings.MaxSavedHistoryCount,
            HistoryRetentionMinutes = settings.HistoryRetentionMinutes,
            ProtectTaggedRecords = settings.ProtectTaggedRecords,
            ProtectTitledRecords = settings.ProtectTitledRecords
        });
        db.SaveChanges();
        transaction.Commit();
        initial.AfterSave(directory, output);
    }
}
