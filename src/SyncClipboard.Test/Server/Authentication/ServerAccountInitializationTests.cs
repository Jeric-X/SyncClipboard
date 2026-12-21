using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class ServerAccountInitializationTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string SettingsPath => Path.Combine(_root.FullName, "appsettings.json");

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private ServerDbContext Open()
    {
        var env = new ServerEnvProvider(Mock.Of<IWebHostEnvironment>(host => host.ContentRootPath == _root.FullName));
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(env.GetDbDir(), "server.db"),
            Pooling = false
        };
        var options = new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(connection.ToString()).Options;
        return new ServerDbContext(options, env);
    }

    private void Start(TextWriter output, string? name = null, string? password = null)
    {
        using var db = Open();
        db.Database.Migrate();
        using var configuration = new ConfigurationManager();
        configuration.AddJsonFile(SettingsPath, optional: true, reloadOnChange: false);
        ServerAccountInitializer.Initialize(db, _root.FullName, configuration, key => key switch
        {
            "SYNCCLIPBOARD_USERNAME" => name,
            "SYNCCLIPBOARD_PASSWORD" => password,
            _ => null
        }, output);
    }

    private static void VerifyOwner(UserEntity user, string name, string password)
    {
        Assert.AreEqual("default_user", user.UserId);
        Assert.IsTrue(user.UserName.AsSpan().SequenceEqual(name));
        Assert.IsTrue(user.PasswordChangeRequired);
        var result = new PasswordHasher<string>().VerifyHashedPassword(name, user.PasswordHash, password);
        Assert.AreNotEqual(PasswordVerificationResult.Failed, result);
    }

    private static void VerifyInitialOutput(UserEntity owner, string output, string? name = null, string? password = null)
    {
        using var reader = new StringReader(output);
        if (name is null || password is null)
            Assert.IsTrue(reader.ReadLine().AsSpan().SequenceEqual($"Initial username: {owner.UserName}"));
        if (password is null)
        {
            const string prefix = "Initial password: ";
            var line = reader.ReadLine();
            Assert.IsTrue(line is not null && line.StartsWith(prefix, StringComparison.Ordinal));
            password = line[prefix.Length..];
        }
        Assert.AreEqual(-1, reader.Peek());
        VerifyOwner(owner, name ?? owner.UserName, password);
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("specified", null)]
    [DataRow(null, "specified:secret")]
    [DataRow("specified", "specified:secret")]
    public void NewInstance_OnlyCreatorReportsGeneratedValues(string? name, string? password)
    {
        using var output = new StringWriter();
        Start(output, name, password);
        using var db = Open();
        var owner = db.Users.Single();
        VerifyInitialOutput(owner, output.ToString(), name, password);
        var settings = db.UserHistorySettings.Single();
        Assert.AreEqual(owner.UserId, settings.UserId);
        Assert.AreEqual(1000u, settings.MaxSavedHistoryCount);
        Assert.AreEqual(0u, settings.HistoryRetentionMinutes);
        Assert.IsTrue(settings.ProtectTaggedRecords);
        Assert.IsTrue(settings.ProtectTitledRecords);

        output.GetStringBuilder().Clear();
        Start(output);
        Assert.AreEqual(0, output.GetStringBuilder().Length);
        var restarted = db.Users.AsNoTracking().Single();
        Assert.IsTrue(restarted.PasswordHash.AsSpan().SequenceEqual(owner.PasswordHash));
        Assert.IsTrue(restarted.PasswordChangeRequired);
    }

    [TestMethod]
    [DataRow(null, "admin", "legacy")]
    [DataRow("environment", "env", "environment")]
    public void Upgrade_ImportsEffectiveCredentialsAndAllPoliciesOnlyOnce(string? envPassword, string name, string password)
    {
        File.WriteAllText(SettingsPath, """
            { "AppSettings": { "Password": "legacy", "MaxSavedHistoryCount": 32,
                "HistoryRetentionMinutes": 90, "ProtectTaggedRecords": false, "ProtectTitledRecords": false } }
            """);
        using var db = Open();
        db.Database.Migrate();
        db.HistoryRecords.Add(new HistoryRecordEntity { UserId = "default_user", Title = "saved" });
        db.Users.Add(new UserEntity
        {
            UserId = "other",
            UserName = "other",
            PasswordHash = "untouched",
            PasswordChangeRequired = false
        });
        db.SaveChanges();

        using var output = new StringWriter();
        Start(output, "env", envPassword);
        var owner = db.Users.Single(user => user.UserId == "default_user");
        VerifyOwner(owner, name, password);
        Assert.AreEqual("saved", db.HistoryRecords.Single(row => row.UserId == owner.UserId).Title);
        owner.PasswordChangeRequired = false;
        owner.UserName = "renamed";
        db.SaveChanges();

        File.WriteAllText(SettingsPath, """{"AppSettings":{"MaxSavedHistoryCount":"invalid","Password":"replacement"}}""");
        Start(output, "replacement", "different");
        Assert.AreEqual(0, output.GetStringBuilder().Length);
        using var reopened = Open();
        var saved = reopened.Users.Single(user => user.UserId == owner.UserId);
        Assert.AreEqual("renamed", saved.UserName);
        Assert.IsTrue(saved.PasswordHash.AsSpan().SequenceEqual(owner.PasswordHash));
        Assert.IsFalse(saved.PasswordChangeRequired);
        Assert.AreEqual("untouched", reopened.Users.Single(user => user.UserId == "other").PasswordHash);
        var settings = reopened.UserHistorySettings.Single();
        Assert.AreEqual(owner.UserId, settings.UserId);
        Assert.AreEqual(32u, settings.MaxSavedHistoryCount);
        Assert.AreEqual(90u, settings.HistoryRetentionMinutes);
        Assert.IsFalse(settings.ProtectTaggedRecords);
        Assert.IsFalse(settings.ProtectTitledRecords);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void PolicyFailure_RollsBackOwnerAndAllowsRetryAfterRestart(bool upgrade)
    {
        const string original = """{"AppSettings":{"UserName":"old","Password":"original"}}""";
        if (upgrade)
            File.WriteAllText(SettingsPath, original);

        // Simulate a process that exits after schema migration but before creating the account.
        using var db = Open();
        db.Database.Migrate();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_policy BEFORE INSERT ON UserHistorySettings
            BEGIN SELECT RAISE(ABORT, 'blocked'); END
            """);

        using var output = new StringWriter();
        Assert.Throws<DbUpdateException>(() => Start(output));
        Assert.IsEmpty(db.Users);
        Assert.IsEmpty(db.UserHistorySettings);
        Assert.AreEqual(0, output.GetStringBuilder().Length);
        if (upgrade)
            Assert.AreEqual(original, File.ReadAllText(SettingsPath));

        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_policy");
        Start(output);
        var user = db.Users.Single();
        Assert.AreEqual(user.UserId, db.UserHistorySettings.Single().UserId);
        if (upgrade)
        {
            VerifyOwner(user, "old", "original");
            Assert.DoesNotContain("original", File.ReadAllText(SettingsPath));
            Assert.AreEqual(0, output.GetStringBuilder().Length);
        }
        else
        {
            VerifyInitialOutput(user, output.ToString());
        }
    }

    [TestMethod]
    public async Task ConcurrentFirstStarts_OnlyOneReportsUsableCredentials()
    {
        var outputs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            using var output = new StringWriter();
            Start(output);
            return output.ToString();
        })));

        using var db = Open();
        var owner = db.Users.Single();
        Assert.AreEqual(owner.UserId, db.UserHistorySettings.Single().UserId);
        VerifyInitialOutput(owner, outputs.Single(text => text.Length > 0));
    }
}
