using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class UserManagementTests
{
    private const string Users = "/api/admin/users";
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    private sealed record Issued(UserSummary User, string TemporaryPassword);

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool embedded, bool management = true)
    {
        WebApplication app;
        if (embedded)
        {
            var path = Path.Combine(_host.Root, "embedded.json");
            File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
            app = Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false),
                db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "initial", new AppSettings(), false)));
        }
        else
        {
            app = _host.Configure("owner", "initial");
        }

        if (!management)
            return app;

        // Only the isolated hosts opt in to member login and administration.
        using var db = _host.OpenDatabase();
        foreach (var member in db.Users.Where(user => user.Role == UserRole.User))
            AuthenticationTestHost.Credentials(app).AddAccount(member);
        app.MapUserManagement();
        return app;
    }

    private static HttpClient Client(WebApplication app)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        return client;
    }

    private async Task Login(HttpClient client, string userName, string password, HttpStatusCode status = HttpStatusCode.NoContent)
    {
        using var response = await client.PostAsJsonAsync("/api/session", new { userName, password }, Token);
        Assert.AreEqual(status, response.StatusCode);
    }

    private async Task Setup(HttpClient client, string userName, string newPassword)
    {
        using var response = await client.PutAsJsonAsync("/api/account/initial-credentials", new { userName, newPassword }, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        await Login(client, userName, newPassword);
    }

    private async Task InitializeOwner(HttpClient client)
    {
        await Login(client, "owner", "initial");
        await Setup(client, "owner", "ready");
    }

    private async Task<UserSummary> Find(HttpClient owner, string name)
    {
        var users = await owner.GetFromJsonAsync<UserSummary[]>(Users, Token);
        return users!.Single(user => user.UserName == name);
    }

    private async Task<Issued> Create(HttpClient client, string userName)
    {
        using var response = await client.PostAsJsonAsync(Users, new { userName }, Token);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<Issued>(Token))!;
    }

    private async Task<HttpResponseMessage> Change(HttpClient client, UserSummary user, string action,
        HttpStatusCode expected = HttpStatusCode.NoContent)
    {
        var method = action == "" ? HttpMethod.Delete : HttpMethod.Post;
        using var request = new HttpRequestMessage(method, $"{Users}/{user.UserId}{action}");
        request.Headers.IfMatch.Add(new($"\"{user.Revision}\""));
        var response = await client.SendAsync(request, Token);
        Assert.AreEqual(expected, response.StatusCode);
        return response;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlyConfiguredOwnerCookieMayManageMembers(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var owner = Client(app);
        owner.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("owner:initial")));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await owner.GetAsync(Users, Token)).StatusCode);
        owner.DefaultRequestHeaders.Authorization = null;
        await Login(owner, "owner", "initial");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await owner.GetAsync(Users, Token)).StatusCode);
        await Setup(owner, "owner", "ready");
        owner.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("owner:ready")));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await owner.GetAsync(Users, Token)).StatusCode);
        owner.DefaultRequestHeaders.Authorization = null;
        owner.DefaultRequestHeaders.Remove("X-SyncClipboard-Request");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(Users, new { userName = "x" }, Token)).StatusCode);
        owner.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        var forged = new { userName = "x", userId = "other", role = "Owner", password = "chosen" };
        Assert.AreEqual(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(Users, forged, Token)).StatusCode);

        var issued = await Create(owner, "default_user");
        using var member = Client(app);
        await Login(member, issued.User.UserName, issued.TemporaryPassword);
        await Setup(member, issued.User.UserName, "member");
        var target = await Find(owner, "owner");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await member.GetAsync(Users, Token)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync(Users, new { userName = "x" }, Token)).StatusCode);
        foreach (var action in new[] { "/reset-password", "/disable", "/enable", "" })
        {
            await Change(member, target with { UserId = "unknown" }, action, HttpStatusCode.Forbidden);
            await Change(owner, target, action, HttpStatusCode.Forbidden);
        }

        var disable = $"{Users}/{issued.User.UserId}/disable";
        Assert.AreEqual((HttpStatusCode)428, (await owner.PostAsync(disable, null, Token)).StatusCode);
        await Change(owner, issued.User, "/disable", HttpStatusCode.PreconditionFailed);
        await Change(owner, target with { UserId = "unknown" }, "/disable", HttpStatusCode.NotFound);
        using var body = await owner.GetFromJsonAsync<JsonDocument>(Users, Token);
        Assert.AreEqual(2, body!.RootElement.GetArrayLength());
        string[] fields = ["userId", "userName", "isOwner", "state", "passwordChangeRequired", "revision"];
        foreach (var row in body.RootElement.EnumerateArray())
            CollectionAssert.AreEquivalent(fields, row.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_DistinguishesNameConflictsFromIdCollisions(bool embedded)
    {
        await using var app = Configure(embedded);
        using var db = _host.OpenDatabase();
        db.UserHistorySettings.Single().MaxSavedHistoryCount = 42;
        db.SaveChanges();
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        var pair = await Task.WhenAll(Create(owner, "Alice"), Create(owner, "alice"));
        Assert.AreEqual(1, pair.Count(result => result.User.UserId == "alice"));
        Assert.AreEqual(1, pair.Count(result => result.User.UserId.Length == 6));
        foreach (var issued in pair)
        {
            Assert.StartsWith("alice", issued.User.UserId);
            Assert.IsFalse(issued.User.IsOwner);
            Assert.IsTrue(issued.User.PasswordChangeRequired);
            var settings = db.UserHistorySettings.Single(row => row.UserId == issued.User.UserId);
            Assert.AreEqual(1000u, settings.MaxSavedHistoryCount);
            Assert.AreEqual(0u, settings.HistoryRetentionMinutes);
            Assert.IsTrue(settings.ProtectTaggedRecords && settings.ProtectTitledRecords);
        }

        var requests = Enumerable.Range(0, 2).Select(_ => owner.PostAsJsonAsync(Users, new { userName = "小猫/🐾" }, Token));
        var responses = await Task.WhenAll(requests);
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, responses.Select(r => r.StatusCode).ToArray());
        var cat = await Find(owner, "小猫/🐾");
        Assert.AreEqual(6, cat.UserId.Length);
        Assert.IsTrue(cat.UserId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_'));
        Assert.AreEqual(3, new[] { cat.UserId, pair[0].User.UserId, pair[1].User.UserId }.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        db.Database.ExecuteSqlRaw("CREATE TRIGGER fail BEFORE INSERT ON UserHistorySettings BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        using var failed = await owner.PostAsJsonAsync(Users, new { userName = "retry" }, Token);
        Assert.AreEqual(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.DoesNotContain("temporaryPassword", await failed.Content.ReadAsStringAsync(Token));
        Assert.IsFalse(db.Users.Any(user => user.UserName == "retry"));
        db.Database.ExecuteSqlRaw("DROP TRIGGER fail");
        await Create(owner, "retry");

        var limit = string.Concat(Enumerable.Repeat("🐾", 64));
        Assert.AreEqual(limit, (await Create(owner, limit)).User.UserName);
        foreach (var userName in new[] { limit + "a", "   ", "user:name", "alice\n" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(Users, new { userName }, Token)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_PreservesSafeAsciiAndUsesShortestAvailableSuffix(bool embedded)
    {
        await using var app = Configure(embedded);
        using var db = _host.OpenDatabase();
        foreach (var c in "abcdefghijklmnopqrstuvwxyz0123456789-_")
        {
            if (c == 'q')
                continue;
            db.Users.Add(new UserEntity
            {
                UserId = "ABCDE" + char.ToUpperInvariant(c),
                UserName = "existing" + c,
                PasswordHash = "unused",
                PasswordChangeRequired = true
            });
        }
        db.SaveChanges();
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);

        var mixed = await Create(owner, "小A.B/🐾-C_123");
        Assert.AreEqual("ab-c_123", mixed.User.UserId);
        Assert.AreEqual("小A.B/🐾-C_123", mixed.User.UserName);
        var collision = await Create(owner, "AB-C_123");
        Assert.StartsWith("ab-c_123", collision.User.UserId);
        Assert.AreEqual(9, collision.User.UserId.Length);

        Assert.AreEqual("a", (await Create(owner, "A")).User.UserId);
        var shortCollision = await Create(owner, "a");
        Assert.StartsWith("a", shortCollision.User.UserId);
        Assert.AreEqual(2, shortCollision.User.UserId.Length);
        var device = await Create(owner, "CON");
        Assert.StartsWith("con", device.User.UserId);
        Assert.AreEqual(4, device.User.UserId.Length);

        Assert.AreEqual("abcde", (await Create(owner, "ABCDE")).User.UserId);
        Assert.AreEqual("abcdeq", (await Create(owner, "aBcDe")).User.UserId);
        var extended = await Create(owner, "abcde");
        Assert.StartsWith("abcde", extended.User.UserId);
        Assert.AreEqual(7, extended.User.UserId.Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisableAndReset_RevokeOnlyCommittedChangesAndRestorePriorState(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        using var member = Client(app);
        var (user, password) = await Create(owner, "小猫/🐾");
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        var directory = Directory.CreateDirectory(env.GetUserDir(user.UserId));
        File.WriteAllText(Path.Combine(directory.FullName, "marker"), "retained");
        await Login(member, user.UserName, password);
        await Change(owner, user, "", HttpStatusCode.Conflict);
        await Change(owner, user, "/disable");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/account", Token)).StatusCode);
        await Login(member, user.UserName, password, HttpStatusCode.Unauthorized);
        var disabled = await Find(owner, user.UserName);
        Assert.AreEqual("disabled", disabled.State);
        await Change(owner, disabled, "/reset-password", HttpStatusCode.Conflict);
        await Change(owner, disabled, "/enable");
        await Login(member, user.UserName, password);
        await Setup(member, "renamed", "secret");

        var renamed = await Find(owner, "renamed");
        Assert.AreEqual(user.UserId, renamed.UserId);
        Assert.AreEqual("retained", File.ReadAllText(Path.Combine(env.GetUserDir(renamed.UserId), "marker")));
        Assert.IsFalse(renamed.PasswordChangeRequired);
        Assert.AreNotEqual(user.UserId, (await Create(owner, user.UserName)).User.UserId);
        await Change(owner, renamed, "/disable");
        await CheckDisabledRetention(app, renamed.UserId);
        await Change(owner, await Find(owner, "renamed"), "/enable");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/account", Token)).StatusCode);
        await Login(member, "renamed", "secret");
        var restored = await Find(owner, "renamed");
        Assert.IsFalse(restored.PasswordChangeRequired);
        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER fail BEFORE UPDATE ON Users BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        using var failed = await Change(owner, restored, "/reset-password", HttpStatusCode.InternalServerError);
        Assert.DoesNotContain("temporaryPassword", await failed.Content.ReadAsStringAsync(Token));
        Assert.AreEqual(HttpStatusCode.OK, (await member.GetAsync("/api/account", Token)).StatusCode);
        Assert.AreEqual(restored, await Find(owner, "renamed"));
        db.Database.ExecuteSqlRaw("DROP TRIGGER fail");

        // Discard the first response, then issue a new temporary password using the refreshed revision.
        (await Change(owner, restored, "/reset-password", HttpStatusCode.OK)).Dispose();
        await Change(owner, restored, "/reset-password", HttpStatusCode.PreconditionFailed);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/account", Token)).StatusCode);
        await Login(member, "renamed", "secret", HttpStatusCode.Unauthorized);
        var pending = await Find(owner, "renamed");
        Assert.IsTrue(pending.PasswordChangeRequired);
        using var reset = await Change(owner, pending, "/reset-password", HttpStatusCode.OK);
        var issued = await reset.Content.ReadFromJsonAsync<Issued>(Token);
        await Login(member, "renamed", issued!.TemporaryPassword);
        await Setup(member, "renamed", "changed");
    }

    private async Task CheckDisabledRetention(WebApplication app, string userId)
    {
        using var db = _host.OpenDatabase();
        db.UserHistorySettings.Single(row => row.UserId == userId).HistoryRetentionMinutes = 1;
        var old = DateTime.UtcNow.AddDays(-1);
        db.HistoryRecords.AddRange(
            new() { UserId = userId, LastModified = old, LastAccessed = old },
            new() { UserId = userId, LastModified = old, LastAccessed = old, Stared = true });
        db.SaveChanges();
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<HistoryService>().ApplyRetentionPoliciesAsync(Token);
        var rows = db.HistoryRecords.AsNoTracking().Where(row => row.UserId == userId);
        Assert.IsTrue(rows.Single(row => !row.Stared).IsDeleted);
        Assert.IsFalse(rows.Single(row => row.Stared).IsDeleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Delete_RollsBackPartialCleanupAndReleasesNameAfterRestart(bool embedded)
    {
        await using (var app = Configure(embedded))
        {
            await app.StartAsync(Token);
            using var owner = Client(app);
            await InitializeOwner(owner);
            var (user, password) = await Create(owner, "member");
            await Change(owner, user, "/disable");
            using var db = _host.OpenDatabase();
            db.HistoryRecords.AddRange(
                new() { UserId = user.UserId, Pinned = true, Stared = true, Title = "protected", Tags = ["label"] },
                new() { UserId = user.UserId, IsDeleted = true },
                new() { UserId = "default_user", Text = "keep" });
            db.SaveChanges();
            db.Database.ExecuteSqlRaw("CREATE TRIGGER fail BEFORE DELETE ON Users BEGIN SELECT RAISE(ABORT, 'blocked'); END");
            await Change(owner, await Find(owner, "member"), "", HttpStatusCode.Accepted);
            var pending = await Find(owner, "member");
            Assert.AreEqual("deleting", pending.State);
            Assert.IsTrue(pending.DeletionFailed);
            await Change(owner, pending, "/enable", HttpStatusCode.Conflict);
            await Change(owner, pending, "", HttpStatusCode.Accepted);
            Assert.AreEqual(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(Users, new { userName = "member" }, Token)).StatusCode);
            using var member = Client(app);
            await Login(member, "member", password, HttpStatusCode.Unauthorized);
            Assert.AreEqual(2, db.HistoryRecords.Count(row => row.UserId == user.UserId));
            Assert.IsTrue(db.UserHistorySettings.Any(row => row.UserId == user.UserId));
            db.Database.ExecuteSqlRaw("DROP TRIGGER fail");
            await app.StopAsync(Token);
        }

        await using var restarted = Configure(embedded);
        await restarted.StartAsync(Token);
        using var browser = Client(restarted);
        await Login(browser, "owner", "ready");
        using var reopened = _host.OpenDatabase();
        Assert.AreEqual("keep", reopened.HistoryRecords.Single().Text);
        Assert.AreEqual("default_user", reopened.UserHistorySettings.Single().UserId);
        Assert.AreEqual("owner", reopened.Users.Single().UserName);
        var replacement = await Create(browser, "member");
        await Change(browser, replacement.User, "/disable");
        await Change(browser, await Find(browser, "member"), "", HttpStatusCode.Accepted);
        Assert.AreEqual("owner", reopened.Users.Single().UserName);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Upgrade_PreservesOwnerHistoryAndKeepsAdministrationOptIn(bool embedded)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_host.Root, "server", "data"));
        using (var legacy = new ServerDbContext())
        {
            legacy.Database.SetConnectionString($"Data Source={Path.Combine(directory.FullName, "history.db")};Pooling=False");
            legacy.GetService<IMigrator>().Migrate("20261117053700_AddHistoryTitle");
            legacy.HistoryRecords.Add(new HistoryRecordEntity { UserId = "default_user", Text = "legacy" });
            legacy.SaveChanges();
        }

        await using (var app = Configure(embedded))
        {
            await app.StartAsync(Token);
            using var owner = Client(app);
            await InitializeOwner(owner);
            await Create(owner, "second");
            await app.StopAsync(Token);
        }

        using var db = _host.OpenDatabase();
        Assert.IsFalse(db.Database.HasPendingModelChanges());
        Assert.AreEqual("legacy", db.HistoryRecords.Single(row => row.UserId == "default_user").Text);
        Assert.AreEqual(UserState.Enabled, db.Users.Single(row => row.Role == UserRole.Owner).State);
        await using var production = Configure(embedded, management: false);
        await production.StartAsync(Token);
        using var browser = Client(production);
        await Login(browser, "owner", "ready");
        Assert.AreEqual(HttpStatusCode.NotFound, (await browser.GetAsync(Users, Token)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisableCancelsOnlyMember_DeleteWaitsForLastWrite_StoppingCancelsRemainingRequests(bool embedded)
    {
        await using var app = Configure(embedded);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        app.MapGet("/writing", async (ServerDbContext db, System.Security.Claims.ClaimsPrincipal user, CancellationToken token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            writing.SetResult();
            await release.Task.WaitAsync(timeout, Token);
            // Model a SQLite insert that was already executing when cancellation arrived.
            db.HistoryRecords.Add(new HistoryRecordEntity { UserId = user.GetUserId(), Text = "late" });
            db.SaveChanges();
        }).RequireAuthorization();
        app.MapGet("/reading", async (CancellationToken token) =>
        {
            using var registration = token.Register(() => stopped.TrySetResult());
            reading.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        }).RequireAuthorization(WebAuthentication.Cookie);
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        var issued = await Create(owner, "member");
        using var member = Client(app);
        await Login(member, "member", issued.TemporaryPassword);
        await Setup(member, "member", "ready");
        member.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("member:ready"u8));

        var read = owner.GetAsync("/reading", Token);
        var write = member.GetAsync("/writing", Token);
        try
        {
            await Task.WhenAll(reading.Task, writing.Task).WaitAsync(timeout, Token);
            await Change(owner, await Find(owner, "member"), "/disable");
            await cancelled.Task.WaitAsync(timeout, Token);
            await Change(owner, await Find(owner, "member"), "", HttpStatusCode.Accepted).WaitAsync(timeout, Token);
            Assert.AreEqual("deleting", (await Find(owner, "member")).State);
            Assert.IsFalse(stopped.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAsync<HttpRequestException>(() => write.WaitAsync(timeout, Token));
        using var db = _host.OpenDatabase();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(timeout);
        while (db.Users.Any(user => user.UserId == issued.User.UserId))
            await Task.Delay(10, deadline.Token);
        Assert.IsFalse(db.HistoryRecords.Any(row => row.UserId == issued.User.UserId));
        await app.StopAsync(deadline.Token);
        await stopped.Task.WaitAsync(deadline.Token);
        await Assert.ThrowsAsync<HttpRequestException>(() => read.WaitAsync(deadline.Token));
    }
}
