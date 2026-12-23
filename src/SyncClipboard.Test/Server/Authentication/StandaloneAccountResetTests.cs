using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class StandaloneAccountResetTests
{
    private readonly AuthenticationTestHost _host = new();
    private string Request => Path.Combine(_host.Root, "reset-password");

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    internal static (string Name, string Password) ReadCredentials(string output)
    {
        using var reader = new StringReader(output);
        var name = reader.ReadLine();
        var password = reader.ReadLine();
        const string userPrefix = "Reset username: ";
        const string passwordPrefix = "Temporary password: ";
        Assert.IsTrue(name is not null && name.StartsWith(userPrefix, StringComparison.Ordinal));
        Assert.IsTrue(password is not null && password.StartsWith(passwordPrefix, StringComparison.Ordinal));
        return (name[userPrefix.Length..], password[passwordPrefix.Length..]);
    }

    [TestMethod]
    public void Reset_PreservesOwnerDataAndOnlyReplacesCredentialsOnExplicitRequest()
    {
        _host.Open("original", "secret");
        using (var db = _host.OpenDatabase())
        {
            db.UserHistorySettings.Single().MaxSavedHistoryCount = 27;
            db.HistoryRecords.Add(new HistoryRecordEntity { UserId = "default_user", Title = "saved" });
            db.SaveChanges();
        }

        var clipboard = Path.Combine(_host.Root, "server", "SyncClipboard.json");
        File.WriteAllText(clipboard, "current");
        var name = "original";
        var password = "secret";
        for (var i = 0; i < 2; i++)
        {
            File.WriteAllText(Request, "");
            using var output = new StringWriter();
            var checker = _host.Open("original", "secret", output);
            Assert.IsFalse(File.Exists(Request));
            var reset = ReadCredentials(output.ToString());
            Assert.IsFalse(checker.Check(name, password));
            Assert.IsFalse(checker.Check(name, reset.Password));
            Assert.IsFalse(checker.Check(reset.Name, password));
            Assert.IsTrue(checker.Check(reset.Name, reset.Password));
            (name, password) = reset;
            output.GetStringBuilder().Clear();
            Assert.IsTrue(_host.Open(output: output).Check(name, password));
            Assert.AreEqual(0, output.GetStringBuilder().Length);
        }

        using var reopened = _host.OpenDatabase();
        Assert.AreEqual("default_user", reopened.Users.Single().UserId);
        Assert.AreEqual(27u, reopened.UserHistorySettings.Single().MaxSavedHistoryCount);
        Assert.AreEqual("saved", reopened.HistoryRecords.Single(row => row.UserId == "default_user").Title);
        Assert.AreEqual("current", File.ReadAllText(clipboard));
    }

    [TestMethod]
    public void Reset_LeavesAnotherUsersCredentialsHistoryAndSettingsIntact()
    {
        _host.Open("owner", "secret");
        var hasher = new PasswordHasher<string>();
        using (var db = _host.OpenDatabase())
        {
            db.Users.Add(new UserEntity
            {
                UserId = "another",
                UserName = "admin",
                PasswordHash = hasher.HashPassword("admin", "other password"),
                PasswordChangeRequired = false
            });
            db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = "another", MaxSavedHistoryCount = 42 });
            db.HistoryRecords.Add(new HistoryRecordEntity { UserId = "another", Title = "other history" });
            db.SaveChanges();
        }

        File.WriteAllText(Request, "");
        _host.Open();
        using var reopened = _host.OpenDatabase();
        Assert.IsFalse(reopened.Users.Any(user => user.UserId == "default_user" && user.UserName == "owner"));
        var other = reopened.Users.Single(user => user.UserId == "another");
        Assert.AreEqual("admin", other.UserName);
        Assert.AreNotEqual(PasswordVerificationResult.Failed,
            hasher.VerifyHashedPassword(other.UserName, other.PasswordHash, "other password"));
        Assert.IsFalse(other.PasswordChangeRequired);
        Assert.AreEqual(42u, reopened.UserHistorySettings.Single(row => row.UserId == "another").MaxSavedHistoryCount);
        Assert.AreEqual("other history", reopened.HistoryRecords.Single(row => row.UserId == "another").Title);
    }

    [TestMethod]
    public void MissingDatabase_DoesNotCreateReplacementAccount()
    {
        File.WriteAllText(Request, "");
        using var output = new StringWriter();
        Assert.Throws<InvalidDataException>(() => _host.Open(output: output));
        Assert.IsFalse(File.Exists(Path.Combine(_host.Root, "server", "data", "server.db")));
        Assert.AreEqual(0, output.GetStringBuilder().Length);
    }

    [TestMethod]
    [DataRow("owner")]
    [DataRow("hash")]
    [DataRow("settings")]
    public void DamagedAccount_CannotBeReplacedByReset(string missing)
    {
        _host.Open("original", "secret");
        using var db = _host.OpenDatabase();
        if (missing == "owner")
            db.Users.ExecuteDelete();
        else if (missing == "hash")
            db.Users.ExecuteUpdate(update => update.SetProperty(user => user.PasswordHash, "invalid"));
        else
            db.UserHistorySettings.ExecuteDelete();

        File.WriteAllText(Request, "");
        using var output = new StringWriter();
        Assert.Throws<InvalidDataException>(() => _host.Open("another", "different", output));
        Assert.AreEqual(0, output.GetStringBuilder().Length);
        Assert.IsFalse(db.Users.Any(user => user.UserName != "original"));
    }

    [TestMethod]
    public void LostOutput_RequiresAnotherExplicitReset()
    {
        _host.Open("original", "secret");
        File.WriteAllText(Request, "");
        var closed = new StringWriter();
        closed.Dispose();
        Assert.Throws<IOException>(() => _host.Open(output: closed));
        using var output = new StringWriter();
        var checker = _host.Open(output: output);
        Assert.IsFalse(checker.Check("original", "secret"));
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.AreEqual(0, output.GetStringBuilder().Length);

        File.WriteAllText(Request, "");
        var recovered = _host.Open(output: output);
        var (name, password) = ReadCredentials(output.ToString());
        Assert.IsTrue(recovered.Check(name, password));
    }

    [TestMethod]
    public void InvalidRequests_CannotResetCredentials()
    {
        _host.Open("original", "secret");
        File.WriteAllText(Request, "not empty");
        Assert.Throws<InvalidDataException>(() => _host.Open());
        File.Delete(Request);
        Directory.CreateDirectory(Request);
        Assert.Throws<InvalidDataException>(() => _host.Open());
        Directory.Delete(Request);
        Assert.IsTrue(_host.Open().Check("original", "secret"));
    }

    [TestMethod]
    [TestCategory("PlatformLinux")]
    [TestCategory("PlatformMacOS")]
    public void SymbolicLink_CannotTriggerReset()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("This test requires Unix symbolic links.");

        _host.Open("original", "secret");
        var target = Path.Combine(_host.Root, "empty");
        File.WriteAllText(target, "");
        File.CreateSymbolicLink(Request, target);
        Assert.Throws<InvalidDataException>(() => _host.Open());
        File.Delete(Request);
        Assert.IsTrue(_host.Open().Check("original", "secret"));
    }

    [TestMethod]
    public void FailedUpdate_DoesNotDiscloseOrReplayCredentials()
    {
        _host.Open("original", "secret");
        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_reset BEFORE UPDATE ON Users
            BEGIN SELECT RAISE(ABORT, 'blocked'); END
            """);
        File.WriteAllText(Request, "");
        using var output = new StringWriter();
        Assert.Throws<SqliteException>(() => _host.Open(output: output));
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_reset");
        Assert.Throws<IOException>(() => _host.Open(output: output));
        Assert.AreEqual(0, output.GetStringBuilder().Length);
        File.Delete(Request + ".pending");
        Assert.IsTrue(_host.Open().Check("original", "secret"));
    }
}
