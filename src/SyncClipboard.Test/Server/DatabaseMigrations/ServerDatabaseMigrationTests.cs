using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;

namespace SyncClipboard.Test.Server.DatabaseMigrations;

[TestClass]
public class ServerDatabaseMigrationTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string DataDir => Path.Combine(_root.FullName, "server", "data");
    private string Legacy => Path.Combine(DataDir, "history.db");
    private string Backup => Path.Combine(Legacy, "history.db.bak");
    private string Current => Path.Combine(DataDir, "server.db");

    [TestCleanup]
    public void Cleanup()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Current }.ToString());
        SqliteConnection.ClearPool(connection);
        _root.Delete(true);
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
        var original = Path.Combine(_root.FullName, "original.db");
        using (var db = Open(original))
        {
            db.Database.OpenConnection();
            db.Database.Migrate();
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
        Assert.Contains("server.db", notice);
        Assert.Contains("history.db.bak", notice);

        foreach (var path in new[] { Current, Backup })
        {
            using var db = Open(path);
            var row = db.HistoryRecords.Single();
            Assert.AreEqual("default_user", row.UserId);
            Assert.AreEqual("saved", row.Title);
            Assert.AreEqual("photo.png", row.FilePaths.Single());
            Assert.IsEmpty(db.Database.GetPendingMigrations());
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
    public async Task EmbeddedServer_CorruptDatabaseReturnsStartupErrorWithoutFallingBack()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Current, "invalid database");
        File.WriteAllText(Legacy, "original");
        using var services = new ServiceCollection().BuildServiceProvider();
        var config = new ServerPara(0, _root.FullName, "user", "password", false, "", "", false, "", false, 0, 0, services);

        await Assert.ThrowsAsync<SqliteException>(() => Web.StartAsync(config));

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
