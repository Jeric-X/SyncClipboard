using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Test.Server.Authentication;
using System.Text.Json;

namespace SyncClipboard.Test.Server.Storage;

[TestClass]
public class StorageQuotaTests
{
    private const string Owner = HistoryService.HARD_CODED_USER_ID;
    private const long MaxBytes = 9_007_199_254_740_991;
    private static readonly InstanceQuota Initial = new(21_474_836_480, new(2_147_483_648, 10_000));
    private readonly AuthenticationTestHost _host = new();
    private string SettingsPath => Path.Combine(_host.Root, "server", "data", "settings.json");
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private static void AssertQuota(UserQuota? quota, InstanceQuota instance, UserQuotaOverrides overrides,
        UserQuotaLimits effective, long? usedBytes)
    {
        Assert.IsNotNull(quota);
        Assert.AreEqual(instance.InstanceBytes, quota.InstanceBytes);
        Assert.AreEqual(instance.Defaults, quota.Defaults);
        Assert.AreEqual(overrides, quota.Overrides);
        Assert.AreEqual(effective, quota.EffectiveLimits);
        Assert.AreEqual(usedBytes, quota.UsedBytes);
    }

    private WebApplication Configure(bool embedded)
    {
        if (!embedded)
            return _host.Configure("owner", "password");

        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        return Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false),
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "password", new AppSettings(), false)));
    }

    private void PrepareUpgrade(bool embedded, bool interrupt)
    {
        var server = Path.Combine(_host.Root, "server");
        var data = Directory.CreateDirectory(Path.Combine(server, "data"));
        using (var db = new ServerDbContext())
        {
            db.Database.SetConnectionString(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(data.FullName, "history.db"),
                Pooling = false
            }.ToString());
            db.GetService<IMigrator>().Migrate("20261117053700_AddHistoryTitle");
            db.HistoryRecords.Add(new() { UserId = Owner, Text = "legacy" });
            db.SaveChanges();
        }

        if (interrupt)
        {
            // Fail after schema migration, before the owner can be imported.
            Directory.CreateDirectory(Path.Combine(server, "history"));
            var conflict = Directory.CreateDirectory(Path.Combine(server, "users", Owner, "history"));
            Assert.Throws<IOException>(() => Configure(embedded));
            conflict.Delete();
        }
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, false)]
    [DataRow(false, true, true)]
    [DataRow(true, true, true)]
    public async Task Startup_DefaultsThenLowerLimitsSurviveRestartWithoutCleanup(bool embedded, bool upgrade, bool interrupt)
    {
        if (upgrade)
            PrepareUpgrade(embedded, interrupt);

        var lowered = new InstanceQuota(100, new(10, 1));
        var overrides = new UserQuotaOverrides(0, null);
        await using (var app = Configure(embedded))
        {
            await app.StartAsync(Token);
            using var scope = app.Services.CreateScope();
            var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            Assert.AreEqual(Initial, await quotas.GetInstanceAsync(Token));
            AssertQuota(await quotas.GetUserAsync(Owner, Token), Initial, new(null, null), Initial.Defaults, 0);
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            Assert.IsFalse(db.Database.HasPendingModelChanges());
            var policy = await db.UserHistorySettings.SingleAsync(Token);
            policy.MaxSavedHistoryCount = 73;
            db.HistoryRecords.AddRange(new HistoryRecordEntity { UserId = Owner, Text = "first" },
                new HistoryRecordEntity { UserId = Owner, Text = "second" });
            await db.SaveChangesAsync(Token);
            await quotas.SaveInstanceAsync(lowered, Token);
            Assert.IsTrue(await quotas.SaveOverridesAsync(Owner, overrides, Token));
            await app.StopAsync(Token);
        }

        await using var restarted = Configure(embedded);
        await restarted.StartAsync(Token);
        using var reopened = restarted.Services.CreateScope();
        var service = reopened.ServiceProvider.GetRequiredService<StorageQuotaService>();
        Assert.AreEqual(lowered, await service.GetInstanceAsync(Token));
        AssertQuota(await service.GetUserAsync(Owner, Token), lowered, overrides, new(0, 1), 0);
        var current = reopened.ServiceProvider.GetRequiredService<ServerDbContext>();
        Assert.AreEqual(Owner, (await current.Users.SingleAsync(u => u.Role == UserRole.Owner, Token)).UserId);
        Assert.AreEqual(73u, (await current.UserHistorySettings.SingleAsync(p => p.UserId == Owner, Token)).MaxSavedHistoryCount);
        var records = await current.HistoryRecords.Where(r => r.UserId == Owner && !r.IsDeleted).Select(r => r.Text).ToListAsync(Token);
        string[] expected = upgrade ? ["legacy", "first", "second"] : ["first", "second"];
        CollectionAssert.AreEquivalent(expected, records);
        await restarted.StopAsync(Token);
    }

    [TestMethod]
    public async Task Overrides_FollowUserIdAndInheritEachCurrentDefaultIndependently()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        const string member = "member";
        Assert.IsFalse(await quotas.SaveOverridesAsync(member, new(1, 2), Token));
        Assert.IsNull(await quotas.GetUserAsync(member, Token));
        db.Users.Add(new() { UserId = member, UserName = Owner, PasswordHash = "unused", PasswordChangeRequired = false });
        await db.SaveChangesAsync(Token);
        Assert.IsTrue(await quotas.SaveOverridesAsync(member, new(null, 0), Token));
        await db.Users.Where(u => u.UserId == member).ExecuteUpdateAsync(s => s.SetProperty(u => u.UserName, "renamed"), Token);
        var limits = new InstanceQuota(MaxBytes, new(MaxBytes, int.MaxValue));
        await quotas.SaveInstanceAsync(limits, Token);
        AssertQuota(await quotas.GetUserAsync(member, Token), limits, new(null, 0), new(MaxBytes, 0), null);
        AssertQuota(await quotas.GetUserAsync(Owner, Token), limits, new(null, null), limits.Defaults, 0);

        Assert.IsTrue(await quotas.SaveOverridesAsync(member, new(MaxBytes, int.MaxValue), Token));
        var unlimited = new InstanceQuota(0, new(0, 0));
        await quotas.SaveInstanceAsync(unlimited, Token);
        await quotas.SaveInstanceAsync(unlimited, Token);
        AssertQuota(await quotas.GetUserAsync(member, Token), unlimited, new(MaxBytes, int.MaxValue), limits.Defaults, null);
        Assert.IsTrue(await quotas.SaveOverridesAsync(member, new(null, null), Token));
        AssertQuota(await quotas.GetUserAsync(member, Token), unlimited, new(null, null), unlimited.Defaults, null);
    }

    [TestMethod]
    public async Task RecreatedAccount_DoesNotInheritDeletedAccountsOverrides()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        const string id = "reused";
        static UserEntity Member() => new()
        {
            UserId = id,
            UserName = "member",
            PasswordHash = "unused",
            PasswordChangeRequired = false
        };
        db.Users.Add(Member());
        await db.SaveChangesAsync(Token);
        Assert.IsTrue(await quotas.SaveOverridesAsync(id, new(42, 0), Token));
        await db.Users.Where(user => user.UserId == id).ExecuteDeleteAsync(Token);
        db.ChangeTracker.Clear();
        db.Users.Add(Member());
        await db.SaveChangesAsync(Token);
        AssertQuota(await quotas.GetUserAsync(id, Token), Initial, new(null, null), Initial.Defaults, null);
    }

    [TestMethod]
    public async Task InaccessibleSettingsFile_KeepsLastPublishedLimits()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var saved = new InstanceQuota(100, new(0, 5));
        await service.SaveInstanceAsync(saved, Token);

        File.Move(SettingsPath, SettingsPath + ".saved");
        Directory.CreateDirectory(SettingsPath);
        try
        {
            await service.SaveInstanceAsync(new(2, new(1, 1)), Token);
            Assert.Fail("Replacing a directory with a file should fail.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows may report access denied for a directory at the target path.
        }
        Assert.AreEqual(saved, await service.GetInstanceAsync(Token));
    }

    [TestMethod]
    [DataRow("""{"storageQuota":{"instanceBytes":0}}""")]
    [DataRow("""{"storageQuota":{"instanceBytes":-1,"defaults":{"storageBytes":1,"historyCount":2}}}""")]
    public async Task InvalidQuotaSection_IsReportedAndCanBeReplaced(string json)
    {
        await using var app = Configure(false);
        await File.WriteAllTextAsync(SettingsPath, json, Token);
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await Assert.ThrowsAsync<InvalidDataException>(() => service.GetInstanceAsync(Token));
        Assert.AreEqual(json, await File.ReadAllTextAsync(SettingsPath, Token));
        await service.SaveInstanceAsync(Initial, Token);
        Assert.AreEqual(Initial, await service.GetInstanceAsync(Token));
    }

    [TestMethod]
    public async Task ConcurrentSectionUpdates_PreserveOtherServerSettings()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var store = scope.ServiceProvider.GetRequiredService<ServerSettingsStore>();
        await File.WriteAllTextAsync(SettingsPath, """{"existing":{"enabled":true}}""", Token);
        Assert.AreEqual(Initial, await service.GetInstanceAsync(Token));
        var limits = new InstanceQuota(20, new(10, 5));
        await Task.WhenAll(service.SaveInstanceAsync(limits, Token), store.SaveAsync<int[]>("other", [1, 2], Token));

        var settings = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(SettingsPath, Token));
        Assert.IsTrue(settings.GetProperty("existing").GetProperty("enabled").GetBoolean());
        Assert.AreEqual(2, settings.GetProperty("other")[1].GetInt32());
        Assert.AreEqual(limits, settings.GetProperty("storageQuota").Deserialize<InstanceQuota>(JsonSerializerOptions.Web));
        Assert.AreEqual(limits, await service.GetInstanceAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Save_ReplacesDamagedServerSettings(bool invalidUtf8)
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        byte[] damaged = invalidUtf8 ? [.. "{\"other\":\""u8, 0xff, .. "\"}"u8] : "{\"other\":"u8.ToArray();
        await File.WriteAllBytesAsync(SettingsPath, damaged, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.GetInstanceAsync(Token));

        var limits = new InstanceQuota(100, new(10, 5));
        await service.SaveInstanceAsync(limits, Token);
        var settings = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(SettingsPath, Token));
        Assert.IsFalse(settings.TryGetProperty("other", out _));
        Assert.AreEqual(limits, settings.GetProperty("storageQuota").Deserialize<InstanceQuota>(JsonSerializerOptions.Web));
        Assert.AreEqual(limits, await service.GetInstanceAsync(Token));
    }

    [TestMethod]
    public async Task InvalidOrFailedSave_PreservesPreviousGroups()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var saved = new UserQuotaOverrides(12, 34);
        Assert.IsTrue(await quotas.SaveOverridesAsync(Owner, saved, Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() => quotas.SaveInstanceAsync(new(1, null!), Token));
        foreach (var invalid in new InstanceQuota[]
        {
            new(-1, new(1, 2)), new(MaxBytes + 1, new(1, 2)), new(1, new(-1, 2)),
            new(1, new(MaxBytes + 1, 2)), new(1, new(1, -1))
        })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => quotas.SaveInstanceAsync(invalid, Token));
        foreach (var invalid in new UserQuotaOverrides[] { new(-1, 2), new(MaxBytes + 1, 2), new(1, -1) })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => quotas.SaveOverridesAsync(Owner, invalid, Token));

        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        await db.Database.OpenConnectionAsync(Token);
        await db.Database.ExecuteSqlRawAsync("PRAGMA query_only = ON", Token);
        try
        {
            await Assert.ThrowsAsync<SqliteException>(() => quotas.SaveOverridesAsync(Owner, new(null, null), Token));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA query_only = OFF", Token);
        }
        Assert.AreEqual(Initial, await quotas.GetInstanceAsync(Token));
        AssertQuota(await quotas.GetUserAsync(Owner, Token), Initial, saved, new(12, 34), 0);
    }

    [TestMethod]
    public void IncompleteGroupsAndInvalidNumbers_AreNotTreatedAsZeroOrInheritance()
    {
        var options = JsonSerializerOptions.Web;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<InstanceQuota>(
            """{"instanceBytes":1,"defaults":{"storageBytes":2}}""", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UserQuotaOverrides>("""{"historyCount":null}""", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UserQuotaOverrides>(
            """{"storageBytes":null,"historyCount":2147483648}""", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UserQuotaOverrides>(
            """{"storageBytes":"1","historyCount":0}""", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UserQuotaOverrides>(
            """{"storageBytes":null,"historyCount":0,"extra":1}""", options));
        Assert.AreEqual(new UserQuotaOverrides(null, 0), JsonSerializer.Deserialize<UserQuotaOverrides>(
            """{"storageBytes":null,"historyCount":0}""", options));
    }

    [TestMethod]
    public async Task LastWriter_ReplacesEvenFieldsUnchangedSinceItsRead()
    {
        await using var app = Configure(false);
        using var first = app.Services.CreateScope();
        using var second = app.Services.CreateScope();
        var earlier = first.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var later = second.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var original = await later.GetInstanceAsync(Token);
        var user = await later.GetUserAsync(Owner, Token);
        Assert.IsNotNull(user);

        await earlier.SaveInstanceAsync(new(1, new(2, 3)), Token);
        Assert.IsTrue(await earlier.SaveOverridesAsync(Owner, new(4, 5), Token));
        var replacement = original with { InstanceBytes = 6 };
        await later.SaveInstanceAsync(replacement, Token);
        Assert.IsTrue(await later.SaveOverridesAsync(Owner, user.Overrides with { StorageBytes = 7 }, Token));

        Assert.AreEqual(replacement, await earlier.GetInstanceAsync(Token));
        AssertQuota(await earlier.GetUserAsync(Owner, Token), replacement, new(7, null), new(7, 10_000), 0);
    }

    [TestMethod]
    public async Task ConcurrentSaves_KeepEachGroupWhole()
    {
        await using var app = Configure(false);
        InstanceQuota[] instances = [new(11, new(12, 13)), new(21, new(22, 23))];
        UserQuotaOverrides[] overrides = [new(null, 14), new(24, null)];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SaveAsync(int index)
        {
            using var scope = app.Services.CreateScope();
            var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            await start.Task;
            await quotas.SaveInstanceAsync(instances[index], Token);
            Assert.IsTrue(await quotas.SaveOverridesAsync(Owner, overrides[index], Token));
        }

        var first = SaveAsync(0);
        var second = SaveAsync(1);
        start.SetResult();
        await Task.WhenAll(first, second);
        using var reader = app.Services.CreateScope();
        var service = reader.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var current = await service.GetInstanceAsync(Token);
        Assert.Contains(current, instances);
        var settings = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(SettingsPath, Token));
        Assert.AreEqual(current, settings.GetProperty("storageQuota").Deserialize<InstanceQuota>(JsonSerializerOptions.Web));
        var user = await service.GetUserAsync(Owner, Token);
        Assert.IsNotNull(user);
        Assert.Contains(user.Overrides, overrides);
    }
}
