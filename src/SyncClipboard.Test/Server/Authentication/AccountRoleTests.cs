using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class AccountRoleTests
{
    [TestMethod]
    public void Users_AllowMultipleMembersButOnlyOneOwner()
    {
        using var host = new AuthenticationTestHost();
        host.Open("owner", "secret");
        using var db = host.OpenDatabase();
        db.Database.ExecuteSqlRaw("""
            INSERT INTO Users (UserId, UserName, PasswordHash, PasswordChangeRequired)
            VALUES ('first', 'default_user', 'unused', 0), ('second', 'second', 'unused', 0)
            """);

        Assert.AreEqual("default_user", db.Users.Single(user => user.Role == UserRole.Owner).UserId);
        var duplicate = Assert.Throws<SqliteException>(() =>
            db.Database.ExecuteSqlRaw("UPDATE Users SET Role = 'Owner' WHERE UserId = 'first'"));
        Assert.AreEqual(SQLitePCL.raw.SQLITE_CONSTRAINT_UNIQUE, duplicate.SqliteExtendedErrorCode);
        var invalid = Assert.Throws<SqliteException>(() =>
            db.Database.ExecuteSqlRaw("UPDATE Users SET Role = 'owner' WHERE UserId = 'first'"));
        Assert.AreEqual(SQLitePCL.raw.SQLITE_CONSTRAINT_CHECK, invalid.SqliteExtendedErrorCode);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RestartAndLocalReset_UseStoredRoleEvenWhenMemberHasInitialId(bool resetFile)
    {
        using var host = new AuthenticationTestHost();
        Directory.CreateDirectory(Path.Combine(host.Root, "server", "data"));
        using var db = host.OpenDatabase();
        db.Database.Migrate();
        const string memberId = "default_user";
        const string ownerId = "other";
        db.Users.Add(new UserEntity
        {
            UserId = ownerId,
            Role = UserRole.Owner,
            UserName = "renamed",
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword("renamed", "secret"),
            PasswordChangeRequired = false
        });
        var ordinary = new UserEntity
        {
            UserId = memberId,
            UserName = memberId,
            Group = "Owner",
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword(memberId, "member"),
            PasswordChangeRequired = true,
            AllowSyncBeforePasswordChange = true
        };
        db.Users.Add(ordinary);
        db.UserHistorySettings.AddRange(new UserHistorySettingsEntity { UserId = ownerId },
            new UserHistorySettingsEntity { UserId = memberId });
        db.SaveChanges();

        var checker = host.Open("replacement", "unused");
        var owner = checker.Authenticate(null, "renamed", "secret").Account;
        Assert.IsNotNull(owner);
        Assert.IsTrue(owner.IsOwner);
        Assert.AreEqual(ownerId, owner.UserId);
        Assert.IsNull(checker.Authenticate(null, memberId, "member").Account);

        // Only this test host loads a second account before multi-user login is enabled.
        checker.AddAccount(ordinary);
        var member = checker.Authenticate(null, memberId, "member").Account;
        Assert.IsNotNull(member);
        Assert.IsFalse(member.IsOwner);
        Assert.IsFalse(checker.CanUseBasic(memberId, member.VersionId, allowsLegacySync: true));

        (string name, string password) reset;
        if (resetFile)
        {
            File.WriteAllText(Path.Combine(host.Root, "reset-password"), "");
            using var output = new StringWriter();
            checker = host.Open(output: output);
            reset = StandaloneAccountResetTests.ReadCredentials(output.ToString());
        }
        else
        {
            reset = checker.ResetOwner(db, checker.CredentialsChanged);
            Assert.AreEqual(member, checker.Authenticate(null, memberId, "member").Account);
        }

        Assert.IsNull(checker.Authenticate(null, "renamed", "secret").Account);
        var recovered = checker.Authenticate(null, reset.name, reset.password).Account;
        Assert.IsNotNull(recovered);
        Assert.IsTrue(recovered.IsOwner);
        Assert.IsTrue(recovered.PasswordChangeRequired);
        Assert.AreEqual(ownerId, recovered.UserId);
        Assert.IsTrue(host.Open().Check(reset.name, reset.password));
        using var reopened = host.OpenDatabase();
        Assert.AreEqual(ownerId, reopened.Users.Single(user => user.Role == UserRole.Owner).UserId);
        var saved = reopened.Users.Single(user => user.UserId == memberId);
        Assert.AreEqual(memberId, saved.UserName);
        Assert.AreEqual(ordinary.Group, saved.Group);
        Assert.AreEqual(ordinary.PasswordHash, saved.PasswordHash);
    }
}
