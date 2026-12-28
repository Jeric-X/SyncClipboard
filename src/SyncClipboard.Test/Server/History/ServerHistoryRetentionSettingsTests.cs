using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SyncClipboard.Server.Core.Controllers;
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
    public async Task Cleanup_RespectsIndependentProtectionAndNotifiesDeletedRecords(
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
            hub.Setup(x => x.Clients.User(HistoryService.HARD_CODED_USER_ID)).Returns(client.Object);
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

            await service.ApplyRetentionPolicyAsync(settings.UserId, token);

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
    [DataRow(true)]
    [DataRow(false)]
    public async Task Retention_ContinuesAfterUsageOrDeletionFailure(bool failUsage)
    {
        var token = TestContext.CancellationTokenSource.Token;
        using var host = new AuthenticationTestHost();
        await using var app = host.Configure("owner", "secret");
        await using var db = host.OpenDatabase();
        const string owner = HistoryService.HARD_CODED_USER_ID;
        const string other = "second";
        (await db.UserHistorySettings.SingleAsync(token)).HistoryRetentionMinutes = 60;
        (await db.UserStorageQuotas.SingleAsync(token)).UsedBytes = 2;
        db.Users.Add(new() { UserId = other, UserName = other, PasswordHash = "unused", PasswordChangeRequired = false });
        db.UserHistorySettings.Add(new() { UserId = other, HistoryRetentionMinutes = 60 });
        db.UserStorageQuotas.Add(new() { UserId = other, UsedBytes = 1 });
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        var old = DateTime.UtcNow.AddDays(-1);
        string AddFile(string user, string hash)
        {
            var folder = Profile.CreateWorkingDir(env.GetUserHistoryDir(user), ProfileType.File, hash);
            File.WriteAllBytes(Path.Combine(folder, "file.bin"), [1]);
            db.HistoryRecords.Add(new()
            {
                UserId = user,
                Type = ProfileType.File,
                Hash = hash,
                TransferDataFile = "file.bin",
                LastModified = old,
                LastAccessed = old
            });
            return folder;
        }

        var first = AddFile(owner, "FIRST");
        var second = AddFile(owner, "SECOND");
        var third = AddFile(other, "THIRD");
        await db.SaveChangesAsync(token);
        await db.Database.ExecuteSqlRawAsync(failUsage ? """
            CREATE TRIGGER fail_cleanup BEFORE UPDATE OF UsedBytes ON UserStorageQuotas
            WHEN OLD.UserId = 'default_user' BEGIN SELECT RAISE(ABORT, 'usage failed'); END;
            """ : """
            CREATE TRIGGER fail_cleanup BEFORE UPDATE OF IsDeleted ON HistoryRecords
            WHEN OLD.UserId = 'default_user' BEGIN SELECT RAISE(ABORT, 'deletion failed'); END;
            """, token);

        var notifications = new List<string>();
        var hub = new Mock<IHubContext<SyncClipboardHub, ISyncClipboardClient>>();
        hub.Setup(x => x.Clients.User(It.IsAny<string>()).RemoteHistoryChanged(It.Is<HistoryRecordDto>(r => r.IsDeleted)))
            .Callback<HistoryRecordDto>(r => notifications.Add(r.Hash)).Returns(Task.CompletedTask);
        await using var services = CreateCleanerServices(host, env, hub.Object);
        var cleaner = services.GetRequiredService<HistoryCleaner>();
        await cleaner.ApplyRetentionPoliciesAsync(token);

        string[] expected = failUsage ? ["FIRST", "SECOND", "THIRD"] : ["THIRD"];
        CollectionAssert.AreEquivalent(expected, notifications);
        var deleted = await db.HistoryRecords.Where(r => r.IsDeleted).Select(r => r.Hash).ToArrayAsync(token);
        CollectionAssert.AreEquivalent(expected, deleted);
        Assert.AreEqual(!failUsage, Directory.Exists(first));
        Assert.AreEqual(!failUsage, Directory.Exists(second));
        Assert.IsFalse(Directory.Exists(third));
        await using var scope = app.Services.CreateAsyncScope();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        Assert.AreEqual(0L, await quotas.GetUserUsedBytesAsync(other, token));
        Assert.AreEqual(2L, await quotas.GetUserUsedBytesAsync(owner, token));
        if (failUsage)
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_cleanup", token);
            var controller = ActivatorUtilities.CreateInstance<StorageController>(scope.ServiceProvider);
            controller.ControllerContext.HttpContext = new DefaultHttpContext();
            Assert.IsInstanceOfType<OkObjectResult>(await controller.RecalculateUser(owner, new(), token));
            Assert.AreEqual(0L, await quotas.GetUserUsedBytesAsync(owner, token));
        }
    }

    [TestMethod]
    public async Task StopAsync_WaitsForInFlightRetentionNotification()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationTokenSource.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var host = new AuthenticationTestHost();
        await using var app = host.Configure("owner", "secret");
        const string owner = HistoryService.HARD_CODED_USER_ID;
        await using (var db = host.OpenDatabase())
        {
            var old = DateTime.UtcNow.AddDays(-1);
            (await db.UserHistorySettings.SingleAsync(token)).HistoryRetentionMinutes = 60;
            db.HistoryRecords.Add(new HistoryRecordEntity
            {
                UserId = owner,
                Type = ProfileType.Text,
                LastAccessed = old,
                LastModified = old,
                CreateTime = old
            });
            await db.SaveChangesAsync(token);
        }

        var notifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Mock<IHubContext<SyncClipboardHub, ISyncClipboardClient>>();
        hub.Setup(x => x.Clients.User(owner).RemoteHistoryChanged(It.Is<HistoryRecordDto>(r => r.IsDeleted)))
            .Callback(() => notifying.TrySetResult()).Returns(() => release.Task.WaitAsync(token));
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        await using var services = CreateCleanerServices(host, env, hub.Object);
        var cleaner = services.GetRequiredService<HistoryCleaner>();

        await cleaner.StartAsync(token);
        await notifying.Task.WaitAsync(token);
        var stopping = cleaner.StopAsync(token);
        var stoppedBeforeNotification = stopping.IsCompleted;
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.IsFalse(stoppedBeforeNotification);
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
        var otherClient = new Mock<ISyncClipboardClient>();
        hub.Setup(x => x.Clients.User(owner)).Returns(client.Object);
        hub.Setup(x => x.Clients.User(other)).Returns(otherClient.Object);
        await using var services = CreateCleanerServices(host, env, hub.Object);
        var cleaner = services.GetRequiredService<HistoryCleaner>();
        await cleaner.ApplyRetentionPoliciesAsync(token);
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

        await cleaner.ApplyRetentionPoliciesAsync(token);
        var deleted = await db.HistoryRecords.Where(r => r.IsDeleted).Select(r => r.UserId + "/" + r.Hash).ToListAsync(token);
        CollectionAssert.AreEquivalent(new[] { owner + "/" + hash, other + "/TITLED" }, deleted);
        client.Verify(c => c.RemoteHistoryChanged(It.Is<HistoryRecordDto>(r => r.Hash == hash)), Times.Once);
        client.VerifyNoOtherCalls();
        otherClient.Verify(c => c.RemoteHistoryChanged(It.Is<HistoryRecordDto>(r => r.Hash == "TITLED" && r.IsDeleted)), Times.Once);
        otherClient.VerifyNoOtherCalls();
        await cleaner.CleanOrphanedFoldersAsync(token);
        var oldPath = Profile.GetFullPath(env.GetUserHistoryDir(owner), ProfileType.File, hash, "shared.bin");
        var attachment = Profile.GetFullPath(env.GetUserHistoryDir(other), ProfileType.File, hash, "shared.bin");
        Assert.IsFalse(File.Exists(oldPath));
        var service = new HistoryService(db, env, hub.Object);
        Assert.AreEqual(0d, (await service.GetStatisticsAsync(owner, token)).TotalFileSizeMB);
        Assert.IsGreaterThan(0d, (await service.GetStatisticsAsync(other, token)).TotalFileSizeMB);
        Assert.IsTrue(File.Exists(attachment));

        var expired = Record(other, "OLD", 0);
        expired.IsDeleted = true;
        expired.LastModified = DateTime.UtcNow.AddDays(-31);
        db.HistoryRecords.Add(expired);
        await db.SaveChangesAsync(token);
        await cleaner.RemoveOutOfDateDeletedRecordsAsync(token);
        Assert.IsFalse(await db.HistoryRecords.AnyAsync(r => r.Hash == "OLD", token));
        Assert.AreEqual(2, await db.HistoryRecords.CountAsync(r => r.IsDeleted, token));
    }

    private static ServiceProvider CreateCleanerServices(AuthenticationTestHost host, IProfileEnv env,
        IHubContext<SyncClipboardHub, ISyncClipboardClient> hub) =>
        new ServiceCollection()
            .AddScoped(_ => host.OpenDatabase())
            .AddScoped(sp => new HistoryService(sp.GetRequiredService<ServerDbContext>(), env, hub))
            .AddSingleton(sp => new HistoryCleaner(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HistoryCleaner>.Instance))
            .BuildServiceProvider();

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
