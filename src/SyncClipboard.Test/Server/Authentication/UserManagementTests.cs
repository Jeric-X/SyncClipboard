using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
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
    private const string Users = "/api/users";
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    private sealed record UserSummary(string UserId, string UserName, bool IsOwner, string State,
        bool PasswordChangeRequired, string Revision, bool? DeletionFailed);

    private sealed record Issued(UserSummary User, string TemporaryPassword);

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool embedded, bool verboseRequests = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _host.Root });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        if (verboseRequests)
            builder.Configuration["Logging:Serilog:LogLevel:Microsoft.AspNetCore"] = "Information";
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (embedded)
        {
            return Web.Configure(builder, false, null,
                db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "initial", new AppSettings(), false)));
        }
        return Web.ConfigureStandalone(builder, key => key switch
        {
            "SYNCCLIPBOARD_USERNAME" => "owner",
            "SYNCCLIPBOARD_PASSWORD" => "initial",
            _ => null
        }, TextWriter.Null);
    }

    private static HttpClient Client(WebApplication app, CookieContainer? cookies = null)
    {
        var handler = new HttpClientHandler { CookieContainer = cookies ?? new() };
        var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };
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
        using var response = await client.PutAsJsonAsync("/api/credentials/initial", new { userName, newPassword }, Token);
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

    private enum UserAction
    {
        ResetPassword,
        Disable,
        Enable,
        Delete
    }

    private static HttpRequestMessage StateRequest(string path, string state) => new(HttpMethod.Patch, path)
    {
        Content = JsonContent.Create(new { state })
    };

    private async Task<HttpResponseMessage> Change(HttpClient client, UserSummary user, UserAction action,
        HttpStatusCode expected = HttpStatusCode.NoContent)
    {
        var path = $"{Users}/{user.UserId}";
        using var request = action switch
        {
            UserAction.ResetPassword => new HttpRequestMessage(HttpMethod.Post, path + "/reset-password"),
            UserAction.Disable => StateRequest(path, "disabled"),
            UserAction.Enable => StateRequest(path, "enabled"),
            UserAction.Delete => new HttpRequestMessage(HttpMethod.Delete, path),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        request.Headers.IfMatch.Add(new($"\"{user.Revision}\""));
        var response = await client.SendAsync(request, Token);
        Assert.AreEqual(expected, response.StatusCode);
        return response;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SharedCookie_RejectsOldTabsWithoutChangingTheNewAccount(bool embedded)
    {
        const string header = "X-SyncClipboard-Session";
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var browser = Client(app);
        await InitializeOwner(browser);
        var (member, password) = await Create(browser, "member");
        using var original = await browser.GetAsync("/api/session", Token);
        var marker = original.Headers.GetValues(header).Single();

        // A second tab replaces the shared cookie. The first still displays the owner's settings.
        await Login(browser, member.UserName, password);
        browser.DefaultRequestHeaders.Add(header, marker);
        var rename = new { userName = "unintended" };
        using var pending = await browser.PutAsJsonAsync("/api/credentials/username", rename, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, pending.StatusCode);

        browser.DefaultRequestHeaders.Remove(header);
        await Setup(browser, member.UserName, "member-password");
        using var current = await browser.GetAsync("/api/session", Token);
        browser.DefaultRequestHeaders.Add(header, marker);
        using var read = await browser.GetAsync(Users, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, read.StatusCode);
        using var error = await read.Content.ReadFromJsonAsync<JsonDocument>(Token);
        Assert.AreEqual("session_changed", error!.RootElement.GetProperty("code").GetString());
        using var write = await browser.PutAsJsonAsync("/api/credentials/username", rename, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, write.StatusCode);
        using var logout = await browser.DeleteAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.Conflict, logout.StatusCode);

        browser.DefaultRequestHeaders.Remove(header);
        browser.DefaultRequestHeaders.Add(header, current.Headers.GetValues(header).Single());
        using var account = await browser.GetFromJsonAsync<JsonDocument>("/api/session", Token);
        Assert.AreEqual(member.UserName, account!.RootElement.GetProperty("userName").GetString());
        using var signedOut = await browser.DeleteAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.NoContent, signedOut.StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Login_WithStalePageMarkerReplacesCurrentSessionOnlyOnSuccess(bool embedded)
    {
        const string header = "X-SyncClipboard-Session";
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        var cookies = new CookieContainer();
        using var browser = Client(app, cookies);
        await InitializeOwner(browser);
        var (member, password) = await Create(browser, "member");
        using var owner = await browser.GetAsync("/api/session", Token);
        await Login(browser, member.UserName, password);

        using var previous = Client(app);
        previous.DefaultRequestHeaders.Add("Cookie", cookies.GetCookieHeader(browser.BaseAddress!));
        browser.DefaultRequestHeaders.Add(header, owner.Headers.GetValues(header).Single());
        await Login(browser, "owner", "wrong", HttpStatusCode.Unauthorized);
        using var current = await previous.GetFromJsonAsync<JsonDocument>("/api/session", Token);
        Assert.AreEqual(member.UserName, current!.RootElement.GetProperty("userName").GetString());

        await Login(browser, "owner", "ready");
        browser.DefaultRequestHeaders.Remove(header);
        using var replaced = await previous.GetAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, replaced.StatusCode);
        using var users = await browser.GetAsync(Users, Token);
        Assert.AreEqual(HttpStatusCode.OK, users.StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AccountLogs_ExcludeCredentialsAndClipboardContent(bool embedded)
    {
        string[] secrets;
        await using (var app = Configure(embedded, verboseRequests: true))
        {
            await app.StartAsync(Token);
            var cookies = new CookieContainer();
            using var owner = Client(app, cookies);
            await Login(owner, "owner", "initial");
            await Setup(owner, "owner", "private-login-password");
            var ticket = cookies.GetCookies(owner.BaseAddress!)[0].Value;
            var change = new { currentPassword = "private-current-password", newPassword = "private-new-password" };
            using var failed = await owner.PutAsJsonAsync("/api/credentials/password", change, Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode);
            using var sync = Client(app);
            var basic = Convert.ToBase64String("owner:private-login-password"u8);
            sync.DefaultRequestHeaders.Authorization = new("Basic", basic);
            (await sync.PutAsJsonAsync("/SyncClipboard.json", new ProfileDto { Text = "clipboard-marker" }, Token))
                .EnsureSuccessStatusCode();
            using var denied = await sync.GetAsync(Users + "?token=private-query", Token);
            var invalid = new { userName = "private-name", password = "private-password" };
            using var rejected = await owner.PostAsJsonAsync(Users, invalid, Token);
            var (user, password) = await Create(owner, "成员/Member");
            using var reset = await Change(owner, user, UserAction.ResetPassword, HttpStatusCode.OK);
            var issued = await reset.Content.ReadFromJsonAsync<Issued>(Token);
            using var disable = await Change(owner, issued!.User, UserAction.Disable);
            using var enable = await Change(owner, await Find(owner, user.UserName), UserAction.Enable);
            await app.StopAsync(Token);
            secrets = [ticket, basic, "private-login-password", change.currentPassword, change.newPassword,
                password, issued.TemporaryPassword, _host.Owner().PasswordHash,
                user.Revision, user.UserName, invalid.userName, invalid.password, "private-query", "clipboard-marker"];
        }

        var directory = Path.Combine(_host.Root, "server", "logs");
        var log = string.Join(Environment.NewLine, Directory.GetFiles(directory, "*.log").Select(File.ReadAllText));
        Assert.Contains("api/users", log);
        Assert.Contains("create_user", log);
        Assert.Contains("operation=disable_user result=success", log);
        Assert.Contains("operation=enable_user result=success", log);
        foreach (var secret in secrets)
            Assert.DoesNotContain(secret, log);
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
        foreach (var action in Enum.GetValues<UserAction>())
        {
            await Change(member, target with { UserId = "unknown" }, action, HttpStatusCode.Forbidden);
            await Change(owner, target, action, HttpStatusCode.Forbidden);
        }

        var path = $"{Users}/{issued.User.UserId}";
        using var missing = StateRequest(path, "disabled");
        Assert.AreEqual(HttpStatusCode.PreconditionRequired, (await owner.SendAsync(missing, Token)).StatusCode);
        using var invalid = StateRequest(path, "disabled");
        invalid.Headers.IfMatch.Add(new($"\"{issued.User.Revision}\"", isWeak: true));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await owner.SendAsync(invalid, Token)).StatusCode);
        await Change(owner, issued.User, UserAction.Disable, HttpStatusCode.PreconditionFailed);
        await Change(owner, target with { UserId = "unknown" }, UserAction.Disable, HttpStatusCode.NotFound);
        using var body = await owner.GetFromJsonAsync<JsonDocument>(Users, Token);
        Assert.AreEqual(2, body!.RootElement.GetArrayLength());
        string[] fields = ["userId", "userName", "isOwner", "state", "passwordChangeRequired", "revision"];
        foreach (var row in body.RootElement.EnumerateArray())
            CollectionAssert.AreEquivalent(fields, row.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Patch_RejectsDeletionAndInvalidChangesWithoutModifyingUser(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        var (member, _) = await Create(owner, "member");
        using var disable = await Change(owner, member, UserAction.Disable);
        var disabled = await Find(owner, member.UserName);

        string[] invalidChanges =
        [
            "{}", """{"state":null}""", """{"state":1}""", """{"state":"unknown"}""", """{"state":"deleting"}""",
            """{"state":"enabled","role":"Owner"}""", """{"state":"disabled","state":"enabled"}"""
        ];
        foreach (var body in invalidChanges)
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"{Users}/{member.UserId}")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.IfMatch.Add(new($"\"{disabled.Revision}\""));
            using var response = await owner.SendAsync(request, Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, body);
        }

        Assert.AreEqual(disabled, await Find(owner, member.UserName));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_RejectsUnsupportedJsonCharset(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        using var content = new StringContent("""{"userName":"member"}""", Encoding.UTF8, "application/json");
        content.Headers.ContentType!.CharSet = "utf-7";
        using var response = await owner.PostAsync(Users, content, Token);
        Assert.AreEqual(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        await Create(owner, "member");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CreateAndReset_IssuePasswordsOnlyOnSuccess(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        using var duplicate = new StringContent("""{"userName":"first","userName":"second"}""", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await owner.PostAsync(Users, duplicate, Token)).StatusCode);

        var (user, password) = await Create(owner, "小猫/🐾");
        using var conflict = await owner.PostAsJsonAsync(Users, new { userName = user.UserName }, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        using var error = await conflict.Content.ReadFromJsonAsync<JsonDocument>(Token);
        Assert.AreEqual("username_taken", error!.RootElement.GetProperty("code").GetString());
        Assert.IsFalse(error.RootElement.TryGetProperty("temporaryPassword", out _));

        using var member = Client(app);
        await Login(member, user.UserName, password);
        await Setup(member, "renamed", "secret");
        var renamed = await Find(owner, "renamed");
        Assert.AreEqual(user.UserId, renamed.UserId);
        Assert.IsFalse(renamed.PasswordChangeRequired);
        await Change(owner, user, UserAction.ResetPassword, HttpStatusCode.PreconditionFailed);
        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER fail BEFORE UPDATE ON Users BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        using var failed = await Change(owner, renamed, UserAction.ResetPassword, HttpStatusCode.InternalServerError);
        Assert.DoesNotContain("temporaryPassword", await failed.Content.ReadAsStringAsync(Token));
        Assert.AreEqual(HttpStatusCode.OK, (await member.GetAsync("/api/session", Token)).StatusCode);
        db.Database.ExecuteSqlRaw("DROP TRIGGER fail");

        // The first response was lost. Refresh the revision before issuing a replacement.
        (await Change(owner, renamed, UserAction.ResetPassword, HttpStatusCode.OK)).Dispose();
        await Change(owner, renamed, UserAction.ResetPassword, HttpStatusCode.PreconditionFailed);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/session", Token)).StatusCode);
        var pending = await Find(owner, "renamed");
        Assert.IsTrue(pending.PasswordChangeRequired);
        using var reset = await Change(owner, pending, UserAction.ResetPassword, HttpStatusCode.OK);
        Assert.IsTrue(reset.Headers.CacheControl?.NoStore);
        var issued = await reset.Content.ReadFromJsonAsync<Issued>(Token);
        Assert.AreEqual(issued!.User, await Find(owner, "renamed"));
        await Login(member, "renamed", issued.TemporaryPassword);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restart_RefreshesDisabledRevisionBeforeEnable(bool embedded)
    {
        UserSummary disabled;
        string password;
        await using (var app = Configure(embedded))
        {
            await app.StartAsync(Token);
            using var owner = Client(app);
            await InitializeOwner(owner);
            var issued = await Create(owner, "member");
            password = issued.TemporaryPassword;
            await Change(owner, issued.User, UserAction.Delete, HttpStatusCode.Conflict);
            await Change(owner, issued.User, UserAction.Disable);
            disabled = await Find(owner, "member");
            Assert.AreEqual("disabled", disabled.State);
            await app.StopAsync(Token);
        }

        await using var restarted = Configure(embedded);
        await restarted.StartAsync(Token);
        using var member = Client(restarted);
        await Login(member, "member", password, HttpStatusCode.Unauthorized);
        using var browser = Client(restarted);
        await Login(browser, "owner", "ready");
        await Change(browser, disabled, UserAction.Enable, HttpStatusCode.PreconditionFailed);
        var current = await Find(browser, "member");
        await Change(browser, current, UserAction.ResetPassword, HttpStatusCode.Conflict);
        await Login(member, "member", password, HttpStatusCode.Unauthorized);
        await Change(browser, current, UserAction.Enable);
        await Login(member, "member", password);
    }

    private async Task WaitForUsers(HttpClient owner, Func<UserSummary[], bool> done)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!done((await owner.GetFromJsonAsync<UserSummary[]>(Users, deadline.Token))!))
            await Task.Delay(25, deadline.Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RepeatDelete_WhileRequestExits_KeepsSamePendingRevision(bool embedded)
    {
        await using var app = Configure(embedded);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        app.MapGet("/hold", async () =>
        {
            started.SetResult();
            await release.Task.WaitAsync(timeout, Token);
        }).RequireAuthorization(WebAuthentication.Session);
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        var (user, password) = await Create(owner, "member");
        using var member = Client(app);
        await Login(member, user.UserName, password);
        var request = member.GetAsync("/hold", Token);
        try
        {
            await started.Task.WaitAsync(timeout, Token);
            await Change(owner, user, UserAction.Disable);
            await Change(owner, await Find(owner, "member"), UserAction.Delete, HttpStatusCode.Accepted);
            var deleting = await Find(owner, "member");
            Assert.AreEqual("deleting", deleting.State);
            Assert.IsFalse(deleting.DeletionFailed);
            await Change(owner, deleting, UserAction.Delete, HttpStatusCode.Accepted);
            Assert.AreEqual(deleting, await Find(owner, "member"));
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAsync<HttpRequestException>(() => request.WaitAsync(timeout, Token));
        await WaitForUsers(owner, users => users.All(u => u.UserId != user.UserId));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Delete_ReportsFailureAndReleasesIdOnlyAfterCleanup(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var owner = Client(app);
        await InitializeOwner(owner);
        var user = (await Create(owner, "member")).User;
        var directory = app.Services.GetRequiredService<ServerEnvProvider>().GetUserDir(user.UserId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "old"), "old");
        using var db = _host.OpenDatabase();
        db.UserStorageQuotas.Where(q => q.UserId == user.UserId).ExecuteUpdate(s => s.SetProperty(q => q.MaxHistoryCount, 7));
        db.Database.ExecuteSqlRaw("CREATE TRIGGER fail BEFORE DELETE ON Users BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        await Change(owner, user, UserAction.Disable);
        await Change(owner, await Find(owner, "member"), UserAction.Delete, HttpStatusCode.Accepted);
        await WaitForUsers(owner, users => users.Any(u => u.UserId == user.UserId && u.DeletionFailed == true));
        var failed = await Find(owner, "member");
        Assert.AreEqual("deleting", failed.State);
        await Change(owner, failed, UserAction.Enable, HttpStatusCode.Conflict);
        db.Database.ExecuteSqlRaw("DROP TRIGGER fail");
        await Change(owner, failed, UserAction.Delete, HttpStatusCode.Accepted);
        await WaitForUsers(owner, users => users.All(u => u.UserId != user.UserId));
        Assert.IsFalse(Directory.Exists(directory));

        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, "restored");
        File.WriteAllText(marker, "manual");
        var replacement = await Create(owner, "member");
        Assert.AreEqual(user.UserId, replacement.User.UserId);
        Assert.AreEqual("manual", File.ReadAllText(marker));
        await Change(owner, user, UserAction.Disable, HttpStatusCode.PreconditionFailed);
        var quota = db.UserStorageQuotas.Single(q => q.UserId == user.UserId);
        Assert.AreEqual(0L, quota.UsedBytes);
        Assert.IsNull(quota.MaxHistoryCount);
        Assert.IsNull(quota.MaxStorageBytes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Upgrade_PreservesOwnerHistoryAndAllowsIndependentMemberLoginAfterRestart(bool embedded)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_host.Root, "server", "data"));
        using (var legacy = new ServerDbContext())
        {
            legacy.Database.SetConnectionString($"Data Source={Path.Combine(directory.FullName, "history.db")};Pooling=False");
            legacy.GetService<IMigrator>().Migrate("20261117053700_AddHistoryTitle");
            legacy.HistoryRecords.Add(new HistoryRecordEntity { UserId = "default_user", Text = "legacy" });
            legacy.SaveChanges();
        }

        UserSummary member;
        await using (var app = Configure(embedded))
        {
            await app.StartAsync(Token);
            using var owner = Client(app);
            await InitializeOwner(owner);
            var issued = await Create(owner, "second");
            using var browser = Client(app);
            await Login(browser, "second", issued.TemporaryPassword);
            await Setup(browser, "renamed", "secret");
            member = await Find(owner, "renamed");
            await app.StopAsync(Token);
        }

        using var db = _host.OpenDatabase();
        Assert.IsFalse(db.Database.HasPendingModelChanges());
        Assert.AreEqual("legacy", db.HistoryRecords.Single(row => row.UserId == "default_user").Text);
        Assert.AreEqual(UserState.Enabled, db.Users.Single(row => row.Role == UserRole.Owner).State);
        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        await using var production = embedded
            ? Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false), _ => { })
            : _host.Configure();
        await production.StartAsync(Token);
        using var user = Client(production);
        await Login(user, "renamed", "secret");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await user.GetAsync(Users, Token)).StatusCode);
        using var admin = Client(production);
        await Login(admin, "owner", "ready");
        await Change(admin, member, UserAction.Disable, HttpStatusCode.PreconditionFailed);
        var current = await Find(admin, "renamed");
        Assert.AreEqual(member.UserId, current.UserId);
        Assert.AreNotEqual(member.Revision, current.Revision);
        Assert.AreEqual(HttpStatusCode.OK, (await user.GetAsync("/api/storage", Token)).StatusCode);
        await Login(user, "renamed", "secret");
    }
}
