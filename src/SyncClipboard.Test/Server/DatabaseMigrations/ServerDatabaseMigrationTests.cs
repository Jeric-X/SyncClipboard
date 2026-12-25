using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Server.Authentication;
using System.Net;

namespace SyncClipboard.Test.Server.DatabaseMigrations;

[TestClass]
public class ServerDatabaseMigrationTests
{
    public TestContext TestContext { get; set; } = null!;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string DataDir => Path.Combine(_root.FullName, "server", "data");
    private string Legacy => Path.Combine(DataDir, "history.db");
    private string Backup => Path.Combine(Legacy, "history.db.bak");
    private string Current => Path.Combine(DataDir, "server.db");

    [TestCleanup]
    public void Cleanup()
    {
        ClearCurrentPool();
        _root.Delete(true);
    }

    private void ClearCurrentPool()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Current }.ToString());
        SqliteConnection.ClearPool(connection);
    }

    private static ServerDbContext Open(string path)
    {
        var db = new ServerDbContext();
        db.Database.SetConnectionString(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        return db;
    }

    private void Start()
    {
        var host = Mock.Of<IWebHostEnvironment>(env => env.ContentRootPath == _root.FullName);
        using var services = new ServiceCollection()
            .AddSingleton(host)
            .AddServerProfileEnvProvider()
            .AddDbContext<ServerDbContext>()
            .BuildServiceProvider();
        MigrationHelper.ApplyMigrations(services, NullLogger.Instance);
    }

    [TestMethod]
    public void FreshInstall_UsesServerDatabaseAndIgnoresLegacyFileOnRestart()
    {
        Start();
        using (var db = Open(Current))
        {
            Assert.IsEmpty(db.Users);
            Assert.IsEmpty(db.UserHistorySettings);
            db.HistoryRecords.Add(new HistoryRecordEntity { Text = "current" });
            db.SaveChanges();
        }

        File.WriteAllText(Legacy, "leave this file alone");
        Start();

        using var reopened = Open(Current);
        Assert.AreEqual("current", reopened.HistoryRecords.Single().Text);
        Assert.AreEqual("leave this file alone", File.ReadAllText(Legacy));
    }

    [TestMethod]
    public void Upgrade_PreservesCommittedWalRecordsInDatabaseAndBackup()
    {
        Directory.CreateDirectory(DataDir);
        const string historyOnlyMigration = "20261117053700_AddHistoryTitle";
        var original = Path.Combine(_root.FullName, "original.db");
        using (var db = Open(original))
        {
            db.Database.OpenConnection();
            db.GetService<IMigrator>().Migrate(historyOnlyMigration);
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            db.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE)");
            db.HistoryRecords.Add(new HistoryRecordEntity
            {
                UserId = "default_user",
                Title = "saved",
                FilePaths = ["photo.png"]
            });
            db.SaveChanges();

            // Reproduce an interrupted shutdown with committed pages still in the WAL.
            File.Copy(original, Legacy);
            File.Copy(original + "-wal", Legacy + "-wal");
        }

        Start();
        using (var downgraded = Open(Legacy))
            Assert.Throws<SqliteException>(() => downgraded.Database.OpenConnection());
        var notice = File.ReadAllText(Path.Combine(Legacy, "NOTICE.txt"));
        Assert.Contains("history.db", notice);

        foreach (var path in new[] { Current, Backup })
        {
            using var db = Open(path);
            var row = db.HistoryRecords.Single();
            Assert.AreEqual("default_user", row.UserId);
            Assert.AreEqual("saved", row.Title);
            Assert.AreEqual("photo.png", row.FilePaths.Single());
            if (path == Backup)
                Assert.AreEqual(historyOnlyMigration, db.Database.GetAppliedMigrations().Last());
            else
            {
                Assert.IsEmpty(db.Database.GetPendingMigrations());
                Assert.IsEmpty(db.Users);
                Assert.IsEmpty(db.UserHistorySettings);
            }
        }

        using (var db = Open(Current))
            db.HistoryRecords.ExecuteDelete();
        Start();
        using var backup = Open(Backup);
        Assert.AreEqual("saved", backup.HistoryRecords.Single().Title);
        using var active = Open(Current);
        Assert.IsEmpty(active.HistoryRecords);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task MigratedDatabase_EnvironmentPairKeepsSyncAfterRestart(bool retry, bool hasHistory)
    {
        using var host = new AuthenticationTestHost();
        var token = TestContext.CancellationTokenSource.Token;
        var legacy = Path.Combine(host.Root, "server", "data", "history.db");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        using (var db = Open(legacy))
        {
            db.GetService<IMigrator>().Migrate("20261117053700_AddHistoryTitle");
            if (hasHistory)
            {
                db.HistoryRecords.Add(new HistoryRecordEntity { UserId = "default_user", Text = "saved" });
                db.SaveChanges();
            }
        }
        if (retry)
        {
            Assert.Throws<InvalidDataException>(() => host.Open("invalid:name", "secret"));
            Directory.Move(legacy, legacy + ".saved");
        }

        File.WriteAllText(host.LegacyPath, """{"AppSettings":{"UserName":"old","Password":"unused"}}""");
        host.Open("user", "secret");
        await using var app = host.Configure("other", "replacement");
        await app.StartAsync(token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("user:secret"u8));
        using var time = await client.GetAsync("/api/time", token);
        Assert.AreEqual(HttpStatusCode.OK, time.StatusCode);
        using var clear = await client.DeleteAsync("/api/history/clear", token);
        Assert.AreEqual(HttpStatusCode.Forbidden, clear.StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnrelatedHistoryFile_DoesNotEnableSyncForEnvironmentPair(bool sqlite)
    {
        using var host = new AuthenticationTestHost();
        var token = TestContext.CancellationTokenSource.Token;
        var data = Directory.CreateDirectory(Path.Combine(host.Root, "server", "data"));
        var legacy = Path.Combine(data.FullName, "history.db");
        if (sqlite)
        {
            using var db = Open(legacy);
            db.Database.ExecuteSqlRaw("CREATE TABLE OtherData (Id INTEGER PRIMARY KEY)");
        }
        else
        {
            File.WriteAllBytes(legacy, []);
        }

        await using var app = host.Configure("user", "secret");
        await app.StartAsync(token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("user:secret"u8));
        using var time = await client.GetAsync("/api/time", token);
        Assert.AreEqual(HttpStatusCode.Forbidden, time.StatusCode);
    }

    [TestMethod]
    public async Task Upgrade_MovesAttachmentsAndImportsOwnerBeforeCleanup()
    {
        using var host = new AuthenticationTestHost();
        var token = TestContext.CancellationTokenSource.Token;
        var server = Path.Combine(host.Root, "server");
        var legacy = Path.Combine(server, "data", "history.db");
        var source = Path.Combine(server, "history");
        var target = Path.Combine(server, "users", "default_user", "history");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        var text = new string('x', 15000);
        var entity = await new TextProfile(text).ToHistoryEntity(source, "default_user", token);
        var relative = Path.Combine(Profile.GetWorkingDirName(entity.Type, entity.Hash), entity.TransferDataFile);
        using (var db = Open(legacy))
        {
            db.GetService<IMigrator>().Migrate("20261117053700_AddHistoryTitle");
            db.HistoryRecords.Add(entity);
            db.SaveChanges();
        }

        const string settings = """
            {"AppSettings":{"UserName":"old","Password":"secret","MaxSavedHistoryCount":12}}
            """;
        File.WriteAllText(host.LegacyPath, settings);
        var conflict = Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep"), "other");
        Assert.Throws<IOException>(() => host.Open());
        Assert.AreEqual("other", File.ReadAllText(Path.Combine(target, "keep")));
        Assert.IsTrue(File.Exists(Path.Combine(source, relative)));
        Assert.AreEqual(settings, File.ReadAllText(host.LegacyPath));
        var backup = Path.Combine(legacy, "history.db.bak");
        using (var db = Open(backup))
            Assert.AreEqual(entity.Hash, db.HistoryRecords.Single().Hash);

        conflict.MoveTo(target + ".saved");
        File.WriteAllText(host.LegacyPath, """{"AppSettings":{"UserName":"old","Password":""}}""");
        Assert.Throws<InvalidDataException>(() => host.Open());
        Assert.IsTrue(File.Exists(backup));
        Assert.IsTrue(File.Exists(Path.Combine(target, relative)));
        Assert.IsFalse(Directory.Exists(source));

        File.WriteAllText(host.LegacyPath, settings);
        Assert.IsTrue(host.Open().Check("old", "secret"));
        await using var app = host.Configure();
        using var scope = app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        Assert.AreEqual(12u, dbContext.UserHistorySettings.Single().MaxSavedHistoryCount);
        var service = scope.ServiceProvider.GetRequiredService<HistoryService>();
        await service.CleanOrphanedFolders(HistoryService.HARD_CODED_USER_ID, token);
        var data = await service.GetTransferDataByProfileId("default_user", Profile.GetProfileId(entity.Type, entity.Hash), token);
        Assert.IsNotNull(data);
        Assert.AreEqual(Path.Combine(target, relative), data.Path);
        Assert.AreEqual(text, File.ReadAllText(data.Path));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Upgrade_RetriesUploadConflictWithoutOverwritingEitherDirectory(bool targetIsFile)
    {
        var server = Path.Combine(_root.FullName, "server");
        var owner = Path.Combine(server, "users", "default_user");
        var history = Directory.CreateDirectory(Path.Combine(server, "history"));
        File.WriteAllText(Path.Combine(history.FullName, "saved"), "history");
        var source = Directory.CreateDirectory(Path.Combine(server, "file", "nested"));
        File.WriteAllText(Path.Combine(source.FullName, "same.bin"), "legacy");
        Directory.CreateDirectory(owner);
        var target = Path.Combine(owner, "file");
        if (targetIsFile)
            File.WriteAllText(target, "keep");
        else
            Directory.CreateDirectory(target);

        Assert.Throws<IOException>(Start);
        Assert.AreEqual("history", File.ReadAllText(Path.Combine(owner, "history", "saved")));
        Assert.AreEqual("legacy", File.ReadAllText(Path.Combine(source.FullName, "same.bin")));
        if (targetIsFile)
        {
            Assert.AreEqual("keep", File.ReadAllText(target));
            File.Move(target, target + ".saved");
        }
        else
        {
            Directory.Move(target, target + ".saved");
        }

        Start();
        Start();
        Assert.IsFalse(Directory.Exists(Path.Combine(server, "file")));
        Assert.AreEqual("legacy", File.ReadAllText(Path.Combine(target, "nested", "same.bin")));
        Assert.AreEqual("history", File.ReadAllText(Path.Combine(owner, "history", "saved")));
    }

    [TestMethod]
    public async Task Upgrade_KeepsLegacyFilesSeparateFromNewUploads()
    {
        const string owner = "default_user";
        const string name = "same.bin";
        var token = TestContext.CancellationTokenSource.Token;
        var source = Directory.CreateDirectory(Path.Combine(_root.FullName, "server", "file"));
        File.WriteAllText(Path.Combine(source.FullName, name), "legacy");
        Start();

        var env = new ServerEnvProvider(Mock.Of<IWebHostEnvironment>(e => e.ContentRootPath == _root.FullName));
        var now = DateTimeOffset.UtcNow;
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var uploads = new PendingUploadStore(env, clock.Object);
        Assert.IsNull(uploads.Acquire(owner, name, null, token));
        using var body = new MemoryStream("new"u8.ToArray());
        await uploads.UploadAsync(owner, name, body, token);
        Assert.IsNull(uploads.Acquire("other", name, null, token));
        uploads.CleanExpired("other", token);
        using (var upload = uploads.Acquire(owner, name, null, token))
        {
            Assert.IsNotNull(upload);
            Assert.AreEqual("new", File.ReadAllText(upload.File.Path));
        }

        now = now.AddMinutes(6);
        uploads.CleanExpired(owner, token);
        Assert.IsNull(uploads.Acquire(owner, name, null, token));
        Assert.AreEqual("legacy", File.ReadAllText(Path.Combine(env.GetPersistentDir(), owner, "file", name)));
    }

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    [DataRow(true)]
    [DataRow(false)]
    public void Upgrade_RejectsLinkedUploadSourceOrOwnerDirectory(bool linkSource)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Assert.Inconclusive("Requires Unix symbolic links.");

        var server = Path.Combine(_root.FullName, "server");
        var users = Directory.CreateDirectory(Path.Combine(server, "users"));
        var other = Directory.CreateDirectory(Path.Combine(users.FullName, "other"));
        var source = Path.Combine(server, "file");
        if (linkSource)
            Directory.CreateSymbolicLink(source, other.FullName);
        else
        {
            Directory.CreateDirectory(source);
            Directory.CreateSymbolicLink(Path.Combine(users.FullName, "default_user"), other.FullName);
        }
        File.WriteAllText(Path.Combine(source, "saved"), "legacy");

        Assert.Throws<IOException>(Start);
        Assert.AreEqual("legacy", File.ReadAllText(Path.Combine(source, "saved")));
        Assert.IsFalse(Directory.Exists(Path.Combine(other.FullName, "file")));
    }

    [TestMethod]
    public void Upgrade_DoesNotMoveUploadsIntoAnOrdinaryAccount()
    {
        Start();
        using (var db = Open(Current))
        {
            db.Users.Add(CreateUser("default_user", "member"));
            db.SaveChanges();
        }
        var source = Directory.CreateDirectory(Path.Combine(_root.FullName, "server", "file"));
        File.WriteAllText(Path.Combine(source.FullName, "saved"), "legacy");

        Assert.Throws<InvalidDataException>(Start);
        Assert.AreEqual("legacy", File.ReadAllText(Path.Combine(source.FullName, "saved")));
    }

    private static UserEntity CreateUser(string id, string name) => new()
    {
        UserId = id,
        UserName = name,
        PasswordHash = $"hash-{id}",
        PasswordChangeRequired = true
    };

    [TestMethod]
    public async Task UserSettings_SurviveRenameHistoryClearAndRestart()
    {
        const string id = "default_user";
        Start();
        using (var db = Open(Current))
        {
            db.Users.AddRange(CreateUser(id, "Alice"), CreateUser("other", "alice"));
            db.UserHistorySettings.AddRange(
                new UserHistorySettingsEntity { UserId = id },
                new UserHistorySettingsEntity { UserId = "other", MaxSavedHistoryCount = 42, ProtectTaggedRecords = false });
            db.HistoryRecords.AddRange(new HistoryRecordEntity { UserId = id }, new HistoryRecordEntity { UserId = "other" });
            db.SaveChanges();
        }

        using (var db = Open(Current))
        {
            var settings = db.UserHistorySettings.Single(row => row.UserId == id);
            Assert.AreEqual(1000u, settings.MaxSavedHistoryCount);
            Assert.AreEqual(0u, settings.HistoryRetentionMinutes);
            Assert.IsTrue(settings.ProtectTaggedRecords);
            Assert.IsTrue(settings.ProtectTitledRecords);
            settings.HistoryRetentionMinutes = 60;
            settings.ProtectTitledRecords = false;
            db.SaveChanges();

            db.Users.Single(user => user.UserId == id).UserName = "renamed";
            db.UserHistorySettings.Single(row => row.UserId == "other").MaxSavedHistoryCount = 0;
            db.SaveChanges();

            var env = new ServerEnvProvider(Mock.Of<IWebHostEnvironment>(e => e.ContentRootPath == _root.FullName));
            var service = new HistoryService(db, env, Mock.Of<IHubContext<SyncClipboardHub, ISyncClipboardClient>>());
            Assert.AreEqual(1, await service.ClearAllAsync(id, TestContext.CancellationTokenSource.Token));
        }

        Start();
        using var reopened = Open(Current);
        Assert.AreEqual("other", reopened.HistoryRecords.Single().UserId);
        var account = reopened.Users.Single(user => user.UserId == id);
        Assert.AreEqual("renamed", account.UserName);
        Assert.AreEqual($"hash-{id}", account.PasswordHash);
        Assert.IsTrue(account.PasswordChangeRequired);
        Assert.AreEqual("alice", reopened.Users.Single(user => user.UserId == "other").UserName);
        var saved = reopened.UserHistorySettings.ToDictionary(row => row.UserId);
        Assert.AreEqual(1000u, saved[id].MaxSavedHistoryCount);
        Assert.AreEqual(60u, saved[id].HistoryRetentionMinutes);
        Assert.IsTrue(saved[id].ProtectTaggedRecords);
        Assert.IsFalse(saved[id].ProtectTitledRecords);
        Assert.AreEqual(0u, saved["other"].MaxSavedHistoryCount);
        Assert.AreEqual(0u, saved["other"].HistoryRetentionMinutes);
        Assert.IsFalse(saved["other"].ProtectTaggedRecords);
        Assert.IsTrue(saved["other"].ProtectTitledRecords);
    }

    [TestMethod]
    public void Users_RejectDuplicateNamesDuplicateSettingsAndOrphanSettings()
    {
        Start();
        using var db = Open(Current);
        db.Users.Add(CreateUser("first", "user"));
        db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = "first" });
        db.SaveChanges();

        AssertConstraintViolation(CreateUser("second", "user"));
        AssertConstraintViolation(new UserHistorySettingsEntity { UserId = "first" });
        AssertConstraintViolation(new UserHistorySettingsEntity { UserId = "missing" });

        void AssertConstraintViolation(object entity)
        {
            db.ChangeTracker.Clear();
            db.Add(entity);
            var error = Assert.Throws<DbUpdateException>(() => db.SaveChanges());
            Assert.IsTrue(error.InnerException is SqliteException { SqliteErrorCode: 19 }, error.Message);
        }
    }

    [TestMethod]
    public void EmbeddedServer_CorruptDatabaseReturnsStartupErrorWithoutFallingBack()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Current, "invalid database");
        File.WriteAllText(Legacy, "original");
        var config = new ServerPara(0, _root.FullName, false, "", "", false, "", false);

        Assert.Throws<SqliteException>(() => Web.ConfigureEmbedded(config, _ => Assert.Fail()));

        // A pooled SQLite handle prevents File.ReadAllText from opening the file on Windows.
        ClearCurrentPool();
        Assert.AreEqual("invalid database", File.ReadAllText(Current));
        Assert.AreEqual("original", File.ReadAllText(Legacy));
    }

    [TestMethod]
    public void FailedUpgrade_LeavesSourceForRetryAndAllowsBackupRemovalAfterRecovery()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Legacy, "invalid database");
        Assert.Throws<SqliteException>(Start);
        Assert.IsFalse(File.Exists(Current));
        Assert.AreEqual("invalid database", File.ReadAllText(Legacy));

        File.Delete(Legacy);
        using (var db = Open(Legacy))
        {
            db.Database.Migrate();
            db.HistoryRecords.Add(new HistoryRecordEntity { Text = "recovered" });
            db.SaveChanges();
        }
        Start();

        using (var backup = Open(Backup))
            Assert.AreEqual("recovered", backup.HistoryRecords.Single().Text);

        Directory.Delete(Legacy, recursive: true);
        Start();
        using var active = Open(Current);
        Assert.AreEqual("recovered", active.HistoryRecords.Single().Text);
    }
}
