using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.CredentialChecker;

namespace SyncClipboard.Server.Core.Utilities;

public sealed class ServerAccountInitializer(Func<string, string?> getEnvironment, TextWriter? output = null)
{
    private const string OwnerId = HistoryService.HARD_CODED_USER_ID;

    public void Initialize(ServerDbContext db, string directory, IConfiguration configuration)
    {
        var initial = new InitialCredentials();
        var created = InitializeIfMissing(db, () =>
        {
            // Consume the migration marker in the owner transaction so a failed import can be retried.
            var migratedHistory = db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS Value FROM sqlite_schema WHERE type = 'table' AND name = 'PendingLegacyAccountImport'
                """).Single() != 0;
            if (migratedHistory)
                db.Database.ExecuteSqlRaw("DROP TABLE PendingLegacyAccountImport");

            var (name, password, allowSync) = initial.Read(configuration, getEnvironment, migratedHistory);
            var settings = configuration.GetSection(nameof(AppSettings)).Get<AppSettings>() ?? new AppSettings();
            return (name, password, settings, allowSync);
        });
        if (created)
            initial.AfterSave(directory, output);
    }

    public static (string UserName, string Password) GenerateCredentials() =>
        (InitialCredentials.GenerateUserName(), InitialCredentials.GeneratePassword());

    public static bool InitializeIfMissing(ServerDbContext db,
        Func<(string UserName, string Password, AppSettings Settings, bool AllowSync)> readInitial)
    {
        // SQLite acquires the write lock before checking the owner, so only one starter generates credentials.
        using var transaction = db.Database.BeginTransaction();
        if (db.Users.Any(user => user.UserId == OwnerId))
        {
            if (!db.UserHistorySettings.Any(row => row.UserId == OwnerId))
                throw new InvalidDataException("Missing history settings for the server owner.");
            return false;
        }

        var (name, password, settings, allowSync) = readInitial();
        db.Users.Add(new UserEntity
        {
            UserId = OwnerId,
            UserName = name,
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword(name, password),
            PasswordChangeRequired = true,
            AllowSyncBeforePasswordChange = allowSync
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
        return true;
    }
}
