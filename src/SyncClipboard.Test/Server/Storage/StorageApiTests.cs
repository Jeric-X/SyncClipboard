using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Test.Server.Storage;

[TestClass]
public class StorageApiTests
{
    private const string Owner = HistoryService.HARD_CODED_USER_ID;
    private const string Member = "second";
    private const string Account = "/api/storage";
    private const string Admin = "/api/server/storage";
    private const string Limits = Admin + "/limits";
    private const string Target = "/api/users/" + Member + "/storage";
    private const string TargetLimits = Target + "/limits";
    private const string Recalculate = "/recalculate";
    private static readonly AuthenticationHeaderValue MemberBasic =
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Owner}:password")));
    private const string Header = "X-SyncClipboard-Request";
    private const string Config = """{"instanceBytes":99,"defaults":{"storageBytes":22,"historyCount":3}}""";
    private const string Overrides = """{"storageBytes":0,"historyCount":null}""";
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool embedded)
    {
        if (!embedded)
            return _host.Configure("owner", "password");

        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        return Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false),
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "password", new AppSettings(), false)));
    }

    private async Task<WebApplication> StartAsync(bool embedded, bool initial = false)
    {
        await using (var setup = Configure(embedded))
        {
            using var db = _host.OpenDatabase();
            db.Users.Single().PasswordChangeRequired = initial;
            db.Users.Add(new()
            {
                UserId = Member,
                UserName = Owner,
                PasswordHash = DatabaseCredentialChecker.HashInitialPassword(Owner, "password"),
                PasswordChangeRequired = false
            });
            db.UserHistorySettings.Add(new() { UserId = Member });
            await db.SaveChangesAsync(Token);
        }

        var app = Configure(embedded);
        await app.StartAsync(Token);
        return app;
    }

    private async Task<HttpClient> LoginAsync(WebApplication app, string userName = "owner")
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(Header, "1");
        using var result = await client.PostAsJsonAsync("/api/session", new { userName, password = "password" }, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, result.StatusCode);
        return client;
    }

    private async Task<JsonElement> SendAsync(HttpClient client, string path, string? body = null,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        var method = body is null ? HttpMethod.Get : path.Contains(Recalculate) ? HttpMethod.Post : HttpMethod.Put;
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, Token);
        Assert.AreEqual(expected, response.StatusCode, $"{method} {path} {body}");
        Assert.IsTrue(response.Headers.CacheControl?.NoStore, $"{method} {path} {expected}");
        return expected is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable
            ? await response.Content.ReadFromJsonAsync<JsonElement>(Token)
            : default;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Storage_RequiresCompletedCookieAndChecksOwnerBeforeTarget(bool embedded)
    {
        await using var app = await StartAsync(embedded, initial: true);
        using var initial = await LoginAsync(app);
        using var member = await LoginAsync(app, Owner);
        using var anonymous = new HttpClient { BaseAddress = member.BaseAddress };
        (string Path, string? Body)[] endpoints =
        [
            (Account, null), (Account + Recalculate, "{}"), (Admin, null), (Limits, Config),
            (Target, null), (TargetLimits, Overrides), (Target + Recalculate, "{}")
        ];
        foreach (var (path, body) in endpoints)
        {
            anonymous.DefaultRequestHeaders.Authorization = null;
            await SendAsync(anonymous, path, body, HttpStatusCode.Unauthorized);
            anonymous.DefaultRequestHeaders.Authorization = MemberBasic;
            await SendAsync(anonymous, path, body, HttpStatusCode.Unauthorized);
            await SendAsync(initial, path, body, HttpStatusCode.Forbidden);
            member.DefaultRequestHeaders.Authorization = MemberBasic;
            await SendAsync(member, path, body, HttpStatusCode.Forbidden);
            member.DefaultRequestHeaders.Authorization = null;
            if (path.StartsWith(Admin) || path.StartsWith(Target))
                await SendAsync(member, path, body, HttpStatusCode.Forbidden);
            if (path.StartsWith(Target))
                await SendAsync(member, path.Replace(Member, "missing"), body, HttpStatusCode.Forbidden);
        }

        await SendAsync(member, Account + "?userId=default_user", null, HttpStatusCode.BadRequest);
        await SendAsync(member, Account + Recalculate + "?userId=default_user", "{}", HttpStatusCode.BadRequest);
        member.DefaultRequestHeaders.Remove(Header);
        await SendAsync(member, Account + Recalculate, "{}", HttpStatusCode.Forbidden);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Writes_RejectInvalidGroupsAndForgedTargetsWithoutChangingData(bool embedded)
    {
        await using var app = await StartAsync(embedded);
        using var owner = await LoginAsync(app);
        using var member = await LoginAsync(app, Owner);
        owner.DefaultRequestHeaders.Authorization = MemberBasic;
        await SendAsync(owner, Target + Recalculate, "{}", HttpStatusCode.Forbidden);
        owner.DefaultRequestHeaders.Authorization = null;
        owner.DefaultRequestHeaders.Remove(Header);
        await SendAsync(owner, Limits, Config, HttpStatusCode.Forbidden);
        await SendAsync(owner, TargetLimits, Overrides, HttpStatusCode.Forbidden);
        await SendAsync(owner, Target + Recalculate, "{}", HttpStatusCode.Forbidden);
        owner.DefaultRequestHeaders.Add(Header, "1");
        const string missing = "/api/users/missing/storage";
        await SendAsync(owner, missing, null, HttpStatusCode.NotFound);
        await SendAsync(owner, missing + "/limits", Overrides, HttpStatusCode.NotFound);
        await SendAsync(owner, missing + Recalculate, "{}", HttpStatusCode.NotFound);
        using var text = new StringContent("{}");
        using var rejected = await owner.PostAsync(Target + Recalculate, text, Token);
        Assert.AreEqual(HttpStatusCode.UnsupportedMediaType, rejected.StatusCode);
        Assert.IsTrue(rejected.Headers.CacheControl?.NoStore);
        foreach (var body in new[] { "", "{", "null", "[]", """{"userId":"default_user"}""" })
        {
            await SendAsync(owner, Target + Recalculate, body, HttpStatusCode.BadRequest);
            await SendAsync(member, Account + Recalculate, body, HttpStatusCode.BadRequest);
        }

        await SendAsync(owner, TargetLimits, Overrides, HttpStatusCode.PreconditionRequired);
        owner.DefaultRequestHeaders.IfMatch.ParseAdd("*");
        await SendAsync(owner, TargetLimits, Overrides, HttpStatusCode.BadRequest);
        owner.DefaultRequestHeaders.IfMatch.Clear();
        MatchMember(owner, app);
        foreach (var body in new[]
        {
            """{"storageBytes":0}""", """{"storageBytes":-1,"historyCount":1}""",
            """{"storageBytes":1,"historyCount":2147483648}""", """{"storageBytes":"1","historyCount":2}""",
            """{"storageBytes":1,"historyCount":2,"usedBytes":10}"""
        })
        {
            await SendAsync(owner, TargetLimits, body, HttpStatusCode.BadRequest);
            var instance = "{\"instanceBytes\":1,\"defaults\":" + body + "}";
            await SendAsync(owner, Limits, instance, HttpStatusCode.BadRequest);
        }
        await SendAsync(owner, Limits, Config.Replace("99", "9007199254740992"), HttpStatusCode.BadRequest);
        await SendAsync(owner, Limits, """{"instanceBytes":1,"defaults":null}""", HttpStatusCode.BadRequest);
        Assert.AreEqual(20L << 30, (await SendAsync(owner, Admin)).GetProperty("instanceBytes").GetInt64());
        var overrides = (await SendAsync(owner, Target)).GetProperty("overrides");
        Assert.AreEqual(JsonValueKind.Null, overrides.GetProperty("storageBytes").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, overrides.GetProperty("historyCount").ValueKind);
    }

    private static void MatchMember(HttpClient client, WebApplication app)
    {
        var revision = AuthenticationTestHost.Credentials(app).GetAccountVersion(Member);
        Assert.IsNotNull(revision);
        client.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{revision}\"");
    }

    private static void AssertUsage(JsonElement result, long bytes, int count)
    {
        var usage = result.GetProperty("usage");
        Assert.AreEqual(bytes, usage.GetProperty("usedBytes").GetInt64());
        Assert.AreEqual(count, usage.GetProperty("activeHistoryCount").GetInt32());
        Assert.IsTrue(usage.GetProperty("measuredAt").TryGetDateTimeOffset(out _));
        Assert.AreEqual("ready", usage.GetProperty("state").GetString());
    }

    private string HistoryPath(string userId) => Path.Combine(_host.Root, "server", "users", userId, "history");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Recalculate_RepairsOnlySelectedUsageAndPreservesLimitsAcrossRestart(bool embedded)
    {
        await using (var app = await StartAsync(embedded))
        {
            using var owner = await LoginAsync(app);
            using var member = await LoginAsync(app, Owner);
            using var db = _host.OpenDatabase();
            db.HistoryRecords.AddRange(
                new HistoryRecordEntity { UserId = Owner, Text = "owner" },
                new HistoryRecordEntity { UserId = Member, Text = "private", Stared = true },
                new HistoryRecordEntity { UserId = Member, Text = "deleted", IsDeleted = true });
            await db.SaveChangesAsync(Token);
            await db.UserStorageQuotas.Where(q => q.UserId == Owner)
                .ExecuteUpdateAsync(set => set.SetProperty(q => q.UsedBytes, 50L), Token);

            var file = Path.Combine(Directory.CreateDirectory(HistoryPath(Member)).FullName, "personal.txt");
            await File.WriteAllTextAsync(file, "private", Token);
            var limits = await SendAsync(owner, Limits, Config);
            Assert.AreEqual(99, limits.GetProperty("instanceBytes").GetInt32());
            MatchMember(owner, app);
            var saved = await SendAsync(owner, TargetLimits, Overrides);
            Assert.AreEqual(0, saved.GetProperty("storageBytes").GetInt64());
            var self = await SendAsync(member, Account);
            AssertUsage(self, 0, 1);
            using var sync = new HttpClient { BaseAddress = member.BaseAddress };
            sync.DefaultRequestHeaders.Authorization = MemberBasic;
            var stats = await sync.GetFromJsonAsync<HistoryStatisticsDto>("/api/history/statistics", Token);
            Assert.IsNotNull(stats);
            Assert.AreEqual(2, stats.TotalCount);
            Assert.AreEqual(1, stats.DeletedCount);
            Assert.AreEqual(0.01, stats.TotalFileSizeMB);
            Assert.AreEqual(2, self.EnumerateObject().Count());
            var effective = self.GetProperty("effectiveLimits");
            Assert.AreEqual(0L, effective.GetProperty("storageBytes").GetInt64());
            Assert.AreEqual(3, effective.GetProperty("historyCount").GetInt32());
            AssertUsage(await SendAsync(owner, Admin), 50, 2);
            AssertUsage(await SendAsync(member, Account + Recalculate, "{}"), 7, 1);
            AssertUsage(await SendAsync(owner, Admin), 57, 2);
            AssertUsage(await SendAsync(owner, Account), 50, 1);
            await File.WriteAllTextAsync(file, "new", Token);
            for (var i = 0; i < 2; i++)
                AssertUsage(await SendAsync(owner, Target + Recalculate, "{}"), 3, 1);
            AssertUsage(await SendAsync(owner, Account + Recalculate, "{}"), 0, 1);
            AssertUsage(await SendAsync(owner, Admin), 3, 2);
            Assert.AreEqual("new", await File.ReadAllTextAsync(file, Token));
            Assert.AreEqual(3, await db.HistoryRecords.CountAsync(Token));
            await File.WriteAllTextAsync(file, "changed", Token);
            await app.StopAsync(Token);
        }

        await using var restarted = Configure(embedded);
        await restarted.StartAsync(Token);
        using var admin = await LoginAsync(restarted);
        var instance = await SendAsync(admin, Admin);
        AssertUsage(instance, 3, 2);
        Assert.AreEqual(99L, instance.GetProperty("instanceBytes").GetInt64());
        var target = await SendAsync(admin, Target);
        AssertUsage(target, 3, 1);
        Assert.AreEqual(0L, target.GetProperty("overrides").GetProperty("storageBytes").GetInt64());
        Assert.DoesNotContain("private", target.GetRawText());
        Assert.DoesNotContain("personal.txt", target.GetRawText());
        MatchMember(admin, restarted);
        await SendAsync(admin, TargetLimits, """{"storageBytes":null,"historyCount":null}""");
        var inherited = (await SendAsync(admin, Target)).GetProperty("effectiveLimits");
        Assert.AreEqual(22L, inherited.GetProperty("storageBytes").GetInt64());
        Assert.AreEqual(3, inherited.GetProperty("historyCount").GetInt32());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QuotaEdit_UsesTargetDefaultsWhenAnotherAccountHasNoMeasurement(bool embedded)
    {
        await using var app = await StartAsync(embedded);
        using var owner = await LoginAsync(app);
        using var db = _host.OpenDatabase();
        await SendAsync(owner, Limits, Config);
        await db.UserStorageQuotas.Where(q => q.UserId == Owner).ExecuteDeleteAsync(Token);

        await SendAsync(owner, Admin, null, HttpStatusCode.ServiceUnavailable);
        var target = await SendAsync(owner, Target);
        AssertUsage(target, 0, 0);
        Assert.AreEqual(22L, target.GetProperty("defaults").GetProperty("storageBytes").GetInt64());
        Assert.AreEqual(3, target.GetProperty("defaults").GetProperty("historyCount").GetInt32());

        MatchMember(owner, app);
        await SendAsync(owner, TargetLimits, Overrides);
        var updated = await SendAsync(owner, Target);
        Assert.AreEqual(22L, updated.GetProperty("defaults").GetProperty("storageBytes").GetInt64());
        Assert.AreEqual(0L, updated.GetProperty("effectiveLimits").GetProperty("storageBytes").GetInt64());
        Assert.AreEqual(3, updated.GetProperty("effectiveLimits").GetProperty("historyCount").GetInt32());
        Assert.AreEqual(JsonValueKind.Null, updated.GetProperty("overrides").GetProperty("historyCount").ValueKind);
        await SendAsync(owner, Admin, null, HttpStatusCode.ServiceUnavailable);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedMeasurement_PreservesLastTotalAndAllowsManualRetry(bool embedded)
    {
        await using var app = await StartAsync(embedded);
        using var owner = await LoginAsync(app);
        using var db = _host.OpenDatabase();
        await db.UserStorageQuotas.Where(q => q.UserId == Member)
            .ExecuteUpdateAsync(set => set.SetProperty(q => q.UsedBytes, 17L), Token);
        var path = HistoryPath(Member);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not a directory", Token);
        var unavailable = await SendAsync(owner, Target + Recalculate, "{}", HttpStatusCode.ServiceUnavailable);
        Assert.AreEqual("storage_unavailable", unavailable.GetProperty("code").GetString());
        AssertUsage(await SendAsync(owner, Target), 17, 0);
        AssertUsage(await SendAsync(owner, Admin), 17, 0);
        File.Delete(path);
        await db.UserStorageQuotas.Where(q => q.UserId == Member).ExecuteDeleteAsync(Token);
        await SendAsync(owner, Target, null, HttpStatusCode.ServiceUnavailable);
        await SendAsync(owner, Admin, null, HttpStatusCode.ServiceUnavailable);
        Directory.CreateDirectory(path);
        AssertUsage(await SendAsync(owner, Target + Recalculate, "{}"), 0, 0);
        AssertUsage(await SendAsync(owner, Admin), 0, 0);
    }
}
