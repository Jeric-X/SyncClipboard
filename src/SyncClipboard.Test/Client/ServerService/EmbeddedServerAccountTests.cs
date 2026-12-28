using Microsoft.EntityFrameworkCore;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.UserServices.ServerService;
using SyncClipboard.Test.Server.Authentication;

namespace SyncClipboard.Test.Client.ServerService;

[TestClass]
public class EmbeddedServerAccountTests
{
    private readonly AuthenticationTestHost _host = new();
    private string ConfigPath => Path.Combine(_host.Root, "desktop.json");

    [TestInitialize]
    public void PrepareDatabase()
    {
        Directory.CreateDirectory(Path.Combine(_host.Root, "server", "data"));
        using var db = _host.OpenDatabase();
        db.Database.Migrate();
    }

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private EmbeddedServerAccount Start()
    {
        using var db = _host.OpenDatabase();
        return EmbeddedServerAccount.Initialize(db, new ConfigBase(ConfigPath).GetConfig<ServerConfig>());
    }

    [TestMethod]
    public void Upgrade_PreservesDesktopConfigAndImportsAllPoliciesOnlyOnce()
    {
        using var services = new ConfigurationTestServices();
        var desktop = new ConfigManager(ConfigPath, services.Upgrader);
        File.WriteAllText(ConfigPath, """
            {"ServerService":{"UserName":"legacy","Password":"old:password","MaxHistoryCount":23,
              "HistoryRetentionMinutes":456,"ProtectTaggedRecords":false,"ProtectTitledRecords":true}}
            """);
        desktop.Load();
        desktop.SetConfig(desktop.GetConfig<ServerConfig>() with { SwitchOn = true, Port = 9876 });
        var original = File.ReadAllText(ConfigPath);

        using var db = _host.OpenDatabase();
        var result = EmbeddedServerAccount.Initialize(db, desktop.GetConfig<ServerConfig>());
        Assert.AreEqual(EmbeddedAccountOrigin.Migrated, result.Origin);
        Assert.IsNull(result.TakeCredentials());
        Assert.AreEqual(original, File.ReadAllText(ConfigPath));
        Assert.IsTrue(_host.Open().Check("legacy", "old:password"));
        var owner = db.Users.Single();
        Assert.AreEqual("default_user", owner.UserId);
        Assert.IsTrue(owner.PasswordChangeRequired);
        var settings = db.UserHistorySettings.Single();
        Assert.AreEqual(owner.UserId, settings.UserId);
        Assert.AreEqual(23u, settings.MaxSavedHistoryCount);
        Assert.AreEqual(456u, settings.HistoryRetentionMinutes);
        Assert.IsFalse(settings.ProtectTaggedRecords);
        Assert.IsTrue(settings.ProtectTitledRecords);

        owner.UserName = "renamed";
        owner.PasswordChangeRequired = false;
        settings.ProtectTitledRecords = false;
        db.SaveChanges();
        File.WriteAllText(ConfigPath, """{"ServerService":{"Password":""}}""");
        var restarted = Start();
        Assert.AreEqual(EmbeddedAccountOrigin.Existing, restarted.Origin);
        Assert.IsNull(restarted.TakeCredentials());
        var checker = _host.Open();
        Assert.IsTrue(checker.Check("renamed", "old:password"));
        Assert.IsFalse(checker.PasswordChangeRequired);
        Assert.IsFalse(db.UserHistorySettings.AsNoTracking().Single().ProtectTitledRecords);
    }

    [TestMethod]
    public void MissingStoredPolicy_DoesNotFallBackToDesktopSettings()
    {
        var original = Start().TakeCredentials();
        Assert.IsNotNull(original);
        using var db = _host.OpenDatabase();
        db.UserHistorySettings.ExecuteDelete();
        File.WriteAllText(ConfigPath, """{"ServerService":{"UserName":"old","Password":"legacy"}}""");

        Assert.Throws<InvalidDataException>(() => Start());
        Assert.IsEmpty(db.UserHistorySettings);
        Assert.IsTrue(db.Users.Single().UserName.AsSpan().SequenceEqual(original.Value.UserName));
    }

    [TestMethod]
    public async Task ConcurrentNewStarts_OnlyCreatorCanSupplyCredentialsOnce()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(Start)));
        var creator = results.Single(result => result.Origin == EmbeddedAccountOrigin.Generated);
        var credentials = creator.TakeCredentials();
        Assert.IsNotNull(credentials);
        Assert.IsTrue(results.All(result => result.TakeCredentials() is null));
        Assert.IsFalse(File.Exists(ConfigPath));
        var checker = _host.Open();
        Assert.IsTrue(checker.Check(credentials.Value.UserName, credentials.Value.Password));
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.IsFalse(checker.Check("admin", "admin"));
        using var db = _host.OpenDatabase();
        var settings = db.UserHistorySettings.Single();
        Assert.AreEqual(1000u, settings.MaxSavedHistoryCount);
        Assert.AreEqual(0u, settings.HistoryRetentionMinutes);
        Assert.IsTrue(settings.ProtectTaggedRecords);
        Assert.IsTrue(settings.ProtectTitledRecords);
        Assert.IsNull(Start().TakeCredentials());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void PolicyFailure_RollsBackAndAllowsRetry(bool upgrade)
    {
        var original = upgrade
            ? """{"ServerService":{"Password":"legacy","ProtectTitledRecords":false}}"""
            : """{"ServerService":{"Port":8765,"ProtectTitledRecords":false}}""";
        File.WriteAllText(ConfigPath, original);
        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_policy BEFORE INSERT ON UserHistorySettings
            BEGIN SELECT RAISE(ABORT, 'blocked'); END
            """);

        Assert.Throws<DbUpdateException>(() => Start());
        Assert.IsEmpty(db.Users);
        Assert.IsEmpty(db.UserHistorySettings);
        Assert.AreEqual(original, File.ReadAllText(ConfigPath));

        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_policy");
        var result = Start();
        var settings = db.UserHistorySettings.Single();
        Assert.IsTrue(settings.ProtectTaggedRecords);
        Assert.IsFalse(settings.ProtectTitledRecords);
        Assert.AreEqual(original, File.ReadAllText(ConfigPath));
        if (upgrade)
        {
            Assert.IsNull(result.TakeCredentials());
            Assert.IsTrue(_host.Open().Check("admin", "legacy"));
        }
        else
        {
            var credentials = result.TakeCredentials();
            Assert.IsNotNull(credentials);
            Assert.IsTrue(_host.Open().Check(credentials.Value.UserName, credentials.Value.Password));
        }
    }

    [TestMethod]
    [DataRow("""{"UserName":"legacy"}""")]
    [DataRow("""{"Password":" "}""")]
    [DataRow("""{"UserName":"bad:name","Password":"legacy"}""")]
    public void InvalidLegacyCredentials_DoNotCreateReplacementAccount(string section)
    {
        File.WriteAllText(ConfigPath, $$"""{"ServerService":{{section}}}""");
        Assert.Throws<InvalidDataException>(() => Start());
        using var db = _host.OpenDatabase();
        Assert.IsEmpty(db.Users);
        Assert.IsEmpty(db.UserHistorySettings);
    }
}
