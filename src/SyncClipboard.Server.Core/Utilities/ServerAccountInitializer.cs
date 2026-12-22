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
            var (name, password) = initial.Read(configuration, getEnvironment);
            var settings = configuration.GetSection(nameof(AppSettings)).Get<AppSettings>() ?? new AppSettings();
            return (name, password, settings);
        });
        if (created)
            initial.AfterSave(directory, output);
    }

    public static (string UserName, string Password) GenerateCredentials() =>
        (InitialCredentials.GenerateUserName(), InitialCredentials.GeneratePassword());

    public static bool InitializeIfMissing(ServerDbContext db,
        Func<(string UserName, string Password, AppSettings Settings)> readInitial)
    {
        // SQLite acquires the write lock before checking the owner, so only one starter generates credentials.
        using var transaction = db.Database.BeginTransaction();
        if (db.Users.Any(user => user.UserId == OwnerId))
        {
            if (!db.UserHistorySettings.Any(row => row.UserId == OwnerId))
                throw new InvalidDataException("Missing history settings for the server owner.");
            return false;
        }

        var (name, password, settings) = readInitial();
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
        return true;
    }
}
