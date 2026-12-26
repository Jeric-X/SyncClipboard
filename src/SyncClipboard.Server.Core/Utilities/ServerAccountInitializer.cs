using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Services.User;

namespace SyncClipboard.Server.Core.Utilities;

public sealed class ServerAccountInitializer(Func<string, string?> getEnvironment, TextWriter? output = null)
{
    private const string InitialOwnerId = HistoryService.HARD_CODED_USER_ID;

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

    internal void Reset(ServerDbContext db, StandaloneAccountReset reset)
    {
        var (name, password, _) = ResetOwner(db, reset.Audit);
        reset.Complete((name, password), output ?? Console.Out);
    }

    internal static (string UserName, string Password, string Hash) ResetOwner(ServerDbContext db, ManagementAudit? audit,
        (string UserId, string UserName, string Hash)? expected = null)
    {
        using var transaction = db.Database.BeginTransaction();
        var owner = db.Users.AsNoTracking().SingleOrDefault(user => user.Role == UserRole.Owner);
        audit?.TargetId = owner?.UserId;
        if (owner is null || !db.UserHistorySettings.Any(row => row.UserId == owner.UserId))
            throw new InvalidDataException("Missing server owner or history settings. Restore server.db before resetting.");

        if (expected is { } previous && previous != (owner.UserId, owner.UserName, owner.PasswordHash))
            throw new InvalidOperationException("The server owner credentials have changed.");

        var checker = new DatabaseCredentialChecker(owner);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (name, password) = GenerateCredentials();
            if (db.Users.Any(user => user.UserName == name) || checker.Check(owner.UserName, password))
                continue;

            var hash = DatabaseCredentialChecker.HashInitialPassword(name, password);
            var count = db.Users.Where(user => user.Role == UserRole.Owner && user.UserId == owner.UserId &&
                user.UserName == owner.UserName && user.PasswordHash == owner.PasswordHash)
                .ExecuteUpdate(setters => setters
                    .SetProperty(user => user.UserName, name)
                    .SetProperty(user => user.PasswordHash, hash)
                    .SetProperty(user => user.PasswordChangeRequired, true)
                    .SetProperty(user => user.AllowSyncBeforePasswordChange, false));
            if (count != 1)
                throw new InvalidOperationException("Could not reset the server owner.");

            transaction.Commit();
            // The embedded host must publish the new credentials and revoke the old ones before logging.
            audit?.OutcomeOnDispose = ("success", "ok");
            return (name, password, hash);
        }

        throw new InvalidOperationException("Could not generate unique server credentials.");
    }

    public static bool InitializeIfMissing(ServerDbContext db,
        Func<(string UserName, string Password, AppSettings Settings, bool AllowSync)> readInitial)
    {
        // SQLite acquires the write lock before checking the owner, so only one starter generates credentials.
        using var transaction = db.Database.BeginTransaction();
        var ownerId = db.Users.Where(user => user.Role == UserRole.Owner).Select(user => user.UserId).SingleOrDefault();
        if (ownerId is not null)
        {
            if (!db.UserHistorySettings.Any(row => row.UserId == ownerId))
                throw new InvalidDataException("Missing history settings for the server owner.");
            return false;
        }

        if (db.Users.Any(user => user.UserId == InitialOwnerId))
            throw new InvalidDataException("The initial server account is not the owner. Restore server.db.");

        var (name, password, settings, allowSync) = readInitial();
        // Only the owner imported from a legacy installation keeps the original login name.
        if (!allowSync && UserNameValidator.GetNewNameError(name) is { } error)
            throw new InvalidDataException($"SYNCCLIPBOARD_USERNAME {error}");

        db.Users.Add(new UserEntity
        {
            UserId = InitialOwnerId,
            Role = UserRole.Owner,
            UserName = name,
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword(name, password),
            PasswordChangeRequired = true,
            AllowSyncBeforePasswordChange = allowSync
        });
        db.UserHistorySettings.Add(new UserHistorySettingsEntity
        {
            UserId = InitialOwnerId,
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
