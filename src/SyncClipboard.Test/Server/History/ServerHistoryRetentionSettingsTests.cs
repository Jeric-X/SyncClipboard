using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Shared.Utilities;
using SyncClipboard.Test.Server.Authentication;

namespace SyncClipboard.Test.Server.History;

[TestClass]
public class ServerHistoryRetentionSettingsTests
{
    private static readonly string[] RecordHashes = ["UNTAGGED", "UNKNOWN", "TAGGED", "STARRED", "PINNED", "ALREADY-DELETED", "TITLED", "EMPTY-TITLE"];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(null, null, false)]
    [DataRow(null, null, true)]
    [DataRow(false, true, false)]
    [DataRow(false, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, false, true)]
    public async Task Cleanup_RespectsIndependentProtectionAndBroadcastsDeletedRecords(
        bool? protectTagged, bool? protectTitled, bool countLimit)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationTokenSource.Token);
        cts.CancelAfter(TimeSpan.FromMinutes(1));
        var token = cts.Token;
        await using var db = new ServerDbContext();
        db.Database.SetConnectionString("Data Source=:memory:");
        await db.Database.OpenConnectionAsync(token);
        await db.Database.MigrateAsync(token);
        var root = Directory.CreateTempSubdirectory("server-tag-cleanup-");
        try
        {
            var env = new Mock<IProfileEnv>();
            env.Setup(x => x.GetPersistentDir()).Returns(root.FullName);
            var client = new Mock<ISyncClipboardClient>();
            var notifications = new List<HistoryRecordDto>();
            client.Setup(x => x.RemoteHistoryChanged(It.IsAny<HistoryRecordDto>()))
                .Callback<HistoryRecordDto>(notifications.Add).Returns(Task.CompletedTask);
            var hub = new Mock<IHubContext<SyncClipboardHub, ISyncClipboardClient>>();
            hub.Setup(x => x.Clients.All).Returns(client.Object);
            var settings = new UserHistorySettingsEntity
            {
                UserId = HistoryService.HARD_CODED_USER_ID,
                MaxSavedHistoryCount = countLimit ? 1u : 0u,
                HistoryRetentionMinutes = countLimit ? 0u : 60u
            };
            if (protectTagged.HasValue)
                settings.ProtectTaggedRecords = protectTagged.Value;
            if (protectTitled.HasValue)
                settings.ProtectTitledRecords = protectTitled.Value;
            db.Users.Add(new UserEntity
            {
                UserId = settings.UserId,
                UserName = "owner",
                PasswordHash = "unused",
                PasswordChangeRequired = false
            });
            db.UserHistorySettings.Add(settings);
            var service = new HistoryService(db, env.Object, hub.Object);
            var records = CreateRecords(countLimit);
            db.AddRange(records);
            await db.SaveChangesAsync(token);

            await service.ApplyRetentionPoliciesAsync(token);

            var saved = await db.HistoryRecords.AsNoTracking().ToDictionaryAsync(r => r.Hash, token);
            Assert.IsTrue(saved["UNTAGGED"].IsDeleted);
            Assert.IsTrue(saved["UNKNOWN"].IsDeleted);
            Assert.IsTrue(saved["EMPTY-TITLE"].IsDeleted);
            Assert.AreEqual(protectTitled == false, saved["TITLED"].IsDeleted);
            Assert.AreEqual(protectTagged == false, saved["TAGGED"].IsDeleted);
            Assert.IsFalse(saved["STARRED"].IsDeleted);
            Assert.IsFalse(saved["PINNED"].IsDeleted);
            Assert.AreEqual(0, saved["ALREADY-DELETED"].Version);
            if (!countLimit)
            {
                Assert.IsFalse(saved["RECENT-ACCESS"].IsDeleted);
                Assert.IsFalse(saved["RECENT-MODIFIED"].IsDeleted);
            }

            List<string> expected = ["UNTAGGED", "UNKNOWN", "EMPTY-TITLE"];
            if (protectTagged == false)
                expected.Add("TAGGED");
            if (protectTitled == false)
                expected.Add("TITLED");
            CollectionAssert.AreEquivalent(expected, notifications.Select(r => r.Hash).ToArray());
            foreach (var notification in notifications)
            {
                Assert.IsTrue(notification.IsDeleted);
                Assert.AreEqual(1, notification.Version);
                Assert.AreEqual(1, saved[notification.Hash].Version);
                CollectionAssert.AreEqual(saved[notification.Hash].Tags, notification.Tags!);
                Assert.AreEqual(saved[notification.Hash].Title, notification.Title);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task StandaloneCleanup_ReloadsCommittedPoliciesAndIsolatesUsers()
    {
        var token = TestContext.CancellationTokenSource.Token;
        using var host = new AuthenticationTestHost();
        await using var app = host.Configure("owner", "secret");
        await using var db = host.OpenDatabase();
        const string owner = HistoryService.HARD_CODED_USER_ID;
        const string other = "another";
        db.Users.Add(new UserEntity
        {
            UserId = other,
            UserName = other,
            PasswordHash = "unused",
            PasswordChangeRequired = true
        });
        db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = other, MaxSavedHistoryCount = 0 });
        var old = DateTime.UtcNow.AddDays(-3);
        HistoryRecordEntity Record(string user, string hash, int hours) => new()
        {
            UserId = user,
            Type = ProfileType.Text,
            Hash = hash,
            LastAccessed = old.AddHours(hours),
            LastModified = old.AddHours(hours)
        };

        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        var source = Path.Combine(host.Root, "shared.bin");
        await File.WriteAllTextAsync(source, "shared data", token);
        var hash = await new FileProfile(source).GetHash(token);
        var transferHash = await Utility.CalculateFileSHA256(source, token);
        HistoryRecordEntity SharedFile(string user)
        {
            var folder = Profile.CreateWorkingDir(env.GetUserHistoryDir(user), ProfileType.File, hash);
            File.Copy(source, Path.Combine(folder, "shared.bin"));
            var record = Record(user, hash, 0);
            record.Type = ProfileType.File;
            record.TransferDataFile = "shared.bin";
            record.TransferDataHash = transferHash;
            record.Tags = ["work"];
            return record;
        }

        var titled = Record(other, "TITLED", 1);
        titled.Title = "Other";
        db.HistoryRecords.AddRange(SharedFile(owner), Record(owner, "RECENT", 1), Record(owner, "LATEST", 2),
            SharedFile(other), titled);
        await db.SaveChangesAsync(token);

        var hub = new Mock<IHubContext<SyncClipboardHub, ISyncClipboardClient>>();
        var client = new Mock<ISyncClipboardClient>();
        hub.Setup(x => x.Clients.All).Returns(client.Object);
        var service = new HistoryService(db, env, hub.Object);
        await service.ApplyRetentionPoliciesAsync(token);
        Assert.IsFalse(await db.HistoryRecords.AnyAsync(r => r.IsDeleted, token));

        await using (var writer = host.OpenDatabase())
        {
            var first = await writer.UserHistorySettings.SingleAsync(s => s.UserId == owner, token);
            first.MaxSavedHistoryCount = 2;
            first.HistoryRetentionMinutes = uint.MaxValue;
            first.ProtectTaggedRecords = false;
            var second = await writer.UserHistorySettings.SingleAsync(s => s.UserId == other, token);
            second.HistoryRetentionMinutes = 60;
            second.ProtectTitledRecords = false;
            await writer.SaveChangesAsync(token);
        }

        await service.ApplyRetentionPoliciesAsync(token);
        var deleted = await db.HistoryRecords.Where(r => r.IsDeleted).Select(r => r.UserId + "/" + r.Hash).ToListAsync(token);
        CollectionAssert.AreEquivalent(new[] { owner + "/" + hash, other + "/TITLED" }, deleted);
        client.Verify(c => c.RemoteHistoryChanged(It.Is<HistoryRecordDto>(r => r.Hash == hash)), Times.Once);
        client.VerifyNoOtherCalls();
        await service.CleanOrphanedFolders(token);
        var profileId = Profile.GetProfileId(ProfileType.File, hash);
        var oldPath = Profile.GetFullPath(env.GetUserHistoryDir(owner), ProfileType.File, hash, "shared.bin");
        var attachment = Profile.GetFullPath(env.GetUserHistoryDir(other), ProfileType.File, hash, "shared.bin");
        Assert.IsFalse(File.Exists(oldPath));
        Assert.AreEqual(0d, (await service.GetStatisticsAsync(owner, token)).TotalFileSizeMB);
        Assert.IsGreaterThan(0d, (await service.GetStatisticsAsync(other, token)).TotalFileSizeMB);
        // A failed disk deletion must not restore access through either download route.
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        File.Copy(source, oldPath);
        Assert.IsNull(await service.GetRecentTransferFile(owner, "shared.bin", token));
        Assert.IsNull(await service.GetTransferDataByProfileId(owner, profileId, token));
        Assert.AreEqual(attachment, await service.GetRecentTransferFile(other, "shared.bin", token));
        Assert.AreEqual(attachment, (await service.GetTransferDataByProfileId(other, profileId, token))?.Path);

        await service.CleanOrphanedFolders(token);
        Assert.IsFalse(File.Exists(oldPath));
        Assert.IsTrue(File.Exists(attachment));

        var expired = Record(other, "OLD", 0);
        expired.IsDeleted = true;
        expired.LastModified = DateTime.UtcNow.AddDays(-31);
        db.HistoryRecords.Add(expired);
        await db.SaveChangesAsync(token);
        await service.RemoveOutOfDateDeletedRecords(token);
        Assert.IsFalse(await db.HistoryRecords.AnyAsync(r => r.Hash == "OLD", token));
        Assert.AreEqual(2, await db.HistoryRecords.CountAsync(r => r.IsDeleted, token));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("../user")]
    [DataRow(@"..\user")]
    [DataRow("/user")]
    [DataRow("User")]
    [DataRow("user.")]
    [DataRow("user ")]
    [DataRow("nul")]
    [DataRow("com1")]
    [DataRow("lpt9")]
    public void HistoryDirectory_RejectsInvalidUserIds(string userId)
    {
        var env = Mock.Of<IProfileEnv>();
        Assert.ThrowsExactly<InvalidDataException>(() => env.GetUserHistoryDir(userId));
    }

    [TestMethod]
    public void HistoryDirectory_RejectsOversizedDirectoryName()
    {
        var env = Mock.Of<IProfileEnv>();
        Assert.ThrowsExactly<InvalidDataException>(() => env.GetUserHistoryDir(new string('a', 256)));
    }

    [TestMethod]
    public async Task NewAccounts_NormalizeInternalIdAndRejectCaseDuplicates()
    {
        var token = TestContext.CancellationTokenSource.Token;
        using var host = new AuthenticationTestHost();
        await using var app = host.Configure("owner", "secret");
        await using var db = host.OpenDatabase();
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        static UserEntity Account(string id, string name) => new()
        {
            UserId = id,
            UserName = name,
            PasswordHash = "unused",
            PasswordChangeRequired = false
        };

        db.Users.Add(Account("UsEr-2_OK", "Alice"));
        await db.SaveChangesAsync(token);
        db.ChangeTracker.Clear();
        var saved = await db.Users.SingleAsync(u => u.UserName == "Alice", token);
        Assert.AreEqual("user-2_ok", saved.UserId);
        Assert.AreEqual(Path.Combine(env.GetPersistentDir(), "user-2_ok", "history"), env.GetUserHistoryDir(saved.UserId));

        db.ChangeTracker.Clear();
        db.Users.Add(Account("USER-2_ok", "Bob"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
    }

    [TestMethod]
    public async Task Upgrade_ReservesLegacyIdsWithoutChangingTheirCase()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var db = new ServerDbContext();
        db.Database.SetConnectionString("Data Source=:memory:");
        await db.Database.OpenConnectionAsync(token);
        await db.GetService<IMigrator>().MigrateAsync("20261222131120_AddInitialSyncPermission", token);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO Users (UserId, UserName, PasswordHash, PasswordChangeRequired)
            VALUES ('Legacy', 'original', 'unused', 0)
            """, token);
        await db.Database.MigrateAsync(token);

        db.Users.Add(new UserEntity
        {
            UserId = "legacy",
            UserName = "new",
            PasswordHash = "unused",
            PasswordChangeRequired = false
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
        Assert.AreEqual("Legacy", (await db.Users.AsNoTracking().SingleAsync(token)).UserId);
    }

    [TestMethod]
    public async Task Cleanup_SkipsLegacyCaseCollisionBeforeProcessingValidUser()
    {
        var token = TestContext.CancellationTokenSource.Token;
        using var host = new AuthenticationTestHost();
        await using var app = host.Configure("owner", "secret");
        await using var db = host.OpenDatabase();
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        const string invalid = "Bad";
        const string alias = "bad";
        const string valid = "user-2_ok";
        var old = DateTime.UtcNow.AddDays(-31);
        await db.GetService<IMigrator>().MigrateAsync("20261222131120_AddInitialSyncPermission", token);
        foreach (var id in new[] { invalid, alias, valid })
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Users (UserId, UserName, PasswordHash, PasswordChangeRequired)
                VALUES ({id}, {id}, 'unused', 0)
                """, token);
            db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = id, HistoryRetentionMinutes = 60 });
            foreach (var hash in new[] { "EXPIRED", "DELETED" })
            {
                db.HistoryRecords.Add(new HistoryRecordEntity
                {
                    UserId = id,
                    Type = ProfileType.File,
                    Hash = hash,
                    LastModified = old,
                    LastAccessed = old,
                    IsDeleted = hash == "DELETED"
                });
            }
        }
        await db.SaveChangesAsync(token);

        await db.Database.MigrateAsync(token);
        var legacy = await db.Users.AsNoTracking().SingleAsync(u => u.UserName == invalid, token);
        Assert.AreEqual(invalid, legacy.UserId);

        static string CreateAttachment(string root, string hash)
        {
            var path = Path.Combine(Profile.CreateWorkingDir(root, ProfileType.File, hash), "data.bin");
            File.WriteAllText(path, "data");
            return path;
        }

        var invalidRoot = Path.Combine(env.GetPersistentDir(), invalid, "history");
        var preserved = CreateAttachment(invalidRoot, "EXPIRED");
        var preservedOrphan = CreateAttachment(invalidRoot, "ORPHAN");
        var shared = CreateAttachment(env.GetUserHistoryDir(alias), "SHARED");
        var expired = CreateAttachment(env.GetUserHistoryDir(valid), "EXPIRED");
        var orphan = CreateAttachment(env.GetUserHistoryDir(valid), "ORPHAN");
        var service = new HistoryService(db, env, Mock.Of<IHubContext<SyncClipboardHub, ISyncClipboardClient>>());

        await service.ApplyRetentionPoliciesAsync(token);
        Assert.IsTrue(File.Exists(preserved));
        Assert.IsFalse(File.Exists(expired));
        await service.CleanOrphanedFolders(token);
        Assert.IsTrue(File.Exists(preservedOrphan));
        Assert.IsTrue(File.Exists(shared));
        Assert.IsFalse(File.Exists(orphan));
        await service.RemoveOutOfDateDeletedRecords(token);

        var records = await db.HistoryRecords.AsNoTracking().ToListAsync(token);
        Assert.IsFalse(records.Single(r => r.UserId == invalid && r.Hash == "EXPIRED").IsDeleted);
        Assert.IsTrue(records.Single(r => r.UserId == invalid && r.Hash == "DELETED").IsDeleted);
        Assert.IsFalse(records.Single(r => r.UserId == alias && r.Hash == "EXPIRED").IsDeleted);
        Assert.IsTrue(records.Single(r => r.UserId == alias && r.Hash == "DELETED").IsDeleted);
        Assert.IsTrue(records.Single(r => r.UserId == valid && r.Hash == "EXPIRED").IsDeleted);
        Assert.IsFalse(records.Any(r => r.UserId == valid && r.Hash == "DELETED"));
    }

    private static List<HistoryRecordEntity> CreateRecords(bool countLimit)
    {
        var old = DateTime.UtcNow.AddDays(-10);
        var records = RecordHashes.Select(hash => new HistoryRecordEntity
        {
            UserId = HistoryService.HARD_CODED_USER_ID,
            Type = ProfileType.Text,
            Hash = hash,
            Tags = hash == "UNKNOWN" ? null : hash is "UNTAGGED" or "TITLED" or "EMPTY-TITLE" ? [] : ["work"],
            Title = hash == "EMPTY-TITLE" ? string.Empty : hash is "TITLED" or "STARRED" or "PINNED" ? "Keep" : null,
            LastModified = old,
            LastAccessed = old,
            Stared = hash == "STARRED",
            Pinned = hash == "PINNED",
            IsDeleted = hash == "ALREADY-DELETED"
        }).ToList();
        if (!countLimit)
        {
            records.Add(new HistoryRecordEntity
            {
                UserId = HistoryService.HARD_CODED_USER_ID,
                Type = ProfileType.Text,
                Hash = "RECENT-ACCESS",
                Tags = ["work"],
                LastModified = old,
                LastAccessed = DateTime.UtcNow
            });
            records.Add(new HistoryRecordEntity
            {
                UserId = HistoryService.HARD_CODED_USER_ID,
                Type = ProfileType.Text,
                Hash = "RECENT-MODIFIED",
                Tags = ["work"],
                LastModified = DateTime.UtcNow,
                LastAccessed = old
            });
        }
        return records;
    }
}
