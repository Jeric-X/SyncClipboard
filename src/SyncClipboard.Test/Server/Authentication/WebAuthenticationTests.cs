using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class WebAuthenticationTests
{
    private readonly AuthenticationTestHost _host = new();
    private const string Header = "X-SyncClipboard-Request";
    private const string Original = "original";
    private const string Replacement = "replacement";
    private static readonly AuthenticationHeaderValue Basic = new("Basic", Convert.ToBase64String("user:original"u8));
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private static HttpClient Browser(WebApplication app, CookieContainer? cookies = null)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = cookies ?? new() };
        var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add(Header, "1");
        return client;
    }

    private async Task<HttpStatusCode> Login(HttpClient client, string password = Original, string userName = "user")
    {
        using var response = await client.PostAsJsonAsync("/api/session", new { userName, password }, Token);
        Assert.IsEmpty(response.Headers.WwwAuthenticate);
        return response.StatusCode;
    }

    private async Task<HttpStatusCode> ChangePassword(HttpClient client, string currentPassword = Original,
        string newPassword = Replacement)
    {
        var change = new { currentPassword, newPassword };
        using var response = await client.PutAsJsonAsync("/api/account/password", change, Token);
        return response.StatusCode;
    }

    private async Task<HttpStatusCode> Setup(HttpClient client, string newPassword = Replacement, string userName = "user")
    {
        var change = new { userName, newPassword };
        using var response = await client.PutAsJsonAsync("/api/account/initial-credentials", change, Token);
        return response.StatusCode;
    }

    private async Task<HttpStatusCode> Rename(HttpClient client, string userName)
    {
        using var response = await client.PutAsJsonAsync("/api/account/username", new { userName }, Token);
        return response.StatusCode;
    }

    private async Task CompleteInitialChange(HttpClient browser)
    {
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement));
    }

    private async Task CheckAccount(HttpClient client, bool? pending, string userName = "user", bool isOwner = true)
    {
        using var response = await client.GetAsync("/api/account", Token);
        Assert.IsEmpty(response.Headers.WwwAuthenticate);
        Assert.IsNull(response.Headers.Location);
        if (pending is null)
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            return;
        }
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        var account = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.AreEqual(3, account.EnumerateObject().Count());
        Assert.AreEqual(isOwner, account.GetProperty("isOwner").GetBoolean());
        Assert.AreEqual(userName, account.GetProperty("userName").GetString());
        Assert.AreEqual(pending.Value, account.GetProperty("passwordChangeRequired").GetBoolean());
    }

    private const string MemberId = "Member_16";
    private const string MemberName = "default_user";

    private sealed class HubIdentity : IHubFilter
    {
        public TaskCompletionSource<string?> Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
        {
            Connected.TrySetResult(context.Context.UserIdentifier);
            return next(context);
        }
    }

    private void SeedMember(bool pending = false)
    {
        _host.Open("owner", Original);
        using var db = _host.OpenDatabase();
        db.Users.Add(new UserEntity
        {
            UserId = MemberId,
            UserName = MemberName,
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword(MemberName, Original),
            PasswordChangeRequired = pending,
            AllowSyncBeforePasswordChange = pending
        });
        db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = MemberId, MaxSavedHistoryCount = 73 });
        db.SaveChanges();
    }

    private WebApplication ConfigureMember(HubIdentity? hub = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _host.Root });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (hub is not null)
            builder.Services.AddSignalR(options => options.AddFilter(hub));
        return Web.ConfigureStandalone(builder, _ => null);
    }

    [TestMethod]
    public async Task CurrentClipboard_InterleavedRequestsUseAuthenticatedIdAcrossRestart()
    {
        SeedMember();
        using var db = _host.OpenDatabase();
        var owner = db.Users.Single(user => user.Role == UserRole.Owner);
        owner.PasswordChangeRequired = false;
        db.SaveChanges();
        var memberHeader = LoginHeader(MemberName, Original);

        async Task<string?> Read(HttpClient client) =>
            (await client.GetFromJsonAsync<ProfileDto>("/SyncClipboard.json?userId=default_user", Token))?.Text;

        async Task Write(HttpClient client, string text)
        {
            var body = new { text, userId = "default_user" };
            using var response = await client.PutAsJsonAsync("/SyncClipboard.json?userId=default_user", body, Token);
            response.EnsureSuccessStatusCode();
        }

        string? lastOwnerText;
        await using (var app = _host.Configure())
        {
            await app.StartAsync(Token);
            using var first = Browser(app);
            using var second = Browser(app);
            first.DefaultRequestHeaders.Authorization = LoginHeader(owner.UserName, Original);
            second.DefaultRequestHeaders.Authorization = memberHeader;
            await Write(first, "owner");
            Assert.AreEqual("", await Read(second));
            await Write(second, "member");
            Assert.AreEqual("owner", await Read(first));
            await Task.WhenAll(Write(first, "owner A"), Write(second, "updated"), Write(first, "owner B"));
            Assert.AreEqual("updated", await Read(second));
            lastOwnerText = await Read(first);
            Assert.IsTrue(lastOwnerText is "owner A" or "owner B");
        }

        await using var restarted = _host.Configure();
        await restarted.StartAsync(Token);
        using var client = Browser(restarted);
        client.DefaultRequestHeaders.Authorization = memberHeader;
        Assert.AreEqual("updated", await Read(client));
        client.DefaultRequestHeaders.Authorization = LoginHeader(owner.UserName, Original);
        Assert.AreEqual(lastOwnerText, await Read(client));
    }

    [TestMethod]
    public async Task CurrentClipboard_FailedReplacementDoesNotPublishUncommittedContent()
    {
        await using var app = _host.Configure("owner", Original);
        var store = app.Services.GetRequiredService<CurrentClipboardStore>();
        const string user = "default_user";
        await store.SaveAsync(user, new ProfileDto { Text = "saved" }, Token);
        var directory = Path.Combine(_host.Root, "server", "users", user);
        var path = Path.Combine(directory, "SyncClipboard.json");
        File.Move(path, path + ".bak");
        Directory.CreateDirectory(path);

        try
        {
            await store.SaveAsync(user, new ProfileDto { Text = "uncommitted" }, Token);
            Assert.Fail("Cannot replace a directory with a clipboard file.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.AreEqual("saved", (await store.ReadAsync(user, Token)).Text);
            Assert.IsEmpty(Directory.EnumerateFiles(directory, "*.tmp"));
        }
    }

    [TestMethod]
    public async Task MemberNamedLikeOwner_CannotUseLegacySyncException()
    {
        SeedMember(pending: true);
        Assert.IsFalse(_host.Open().Check(MemberName, Original));
        await using var app = ConfigureMember();
        await app.StartAsync(Token);
        using var client = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(client, Original, MemberName));
        await CheckAccount(client, true, MemberName, isOwner: false);
        client.DefaultRequestHeaders.Authorization = LoginHeader(MemberName, Original);
        await CheckPendingPermissions(client, canSync: false);
    }

    [TestMethod]
    public async Task MemberIdentity_BindsCookieBasicAndHubAcrossRenameAndRestart()
    {
        const string renamed = "改名/用户";
        SeedMember();
        var identity = new HubIdentity();
        await using (var app = ConfigureMember(identity))
        {
            app.MapGet("/admin", () => "admin").RequireAuthorization(policy => policy
                .AddAuthenticationSchemes("BasicAuthentication").RequireRole("Owner", "Admin"));
            await app.StartAsync(Token);
            using var client = Browser(app);
            var login = new { userName = MemberName, password = Original, userId = "default_user", role = "Owner" };
            using var session = await client.PostAsJsonAsync("/api/session", login, Token);
            Assert.AreEqual(HttpStatusCode.NoContent, session.StatusCode);
            await CheckAccount(client, false, MemberName, isOwner: false);
            var settings = await client.GetFromJsonAsync<UserHistorySettings>(
                "/api/account/history-settings?userId=default_user", Token);
            Assert.AreEqual(73u, settings!.MaxSavedHistoryCount);

            var authorization = LoginHeader(MemberName, Original);
            client.DefaultRequestHeaders.Authorization = authorization;
            using var admin = await client.GetAsync("/admin", Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, admin.StatusCode);
            await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
                options => options.Headers["Authorization"] = authorization.ToString()).Build();
            await hub.StartAsync(Token);
            Assert.AreEqual(MemberId, await identity.Connected.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));

            using var upload = await client.PutAsync("/file/member.txt", new StringContent("member text"), Token);
            Assert.AreEqual(HttpStatusCode.OK, upload.StatusCode);
            var profile = new { type = "File", dataName = "member.txt", hasData = true, userId = "default_user" };
            using var saved = await client.PutAsJsonAsync("/SyncClipboard.json?userId=default_user", profile, Token);
            Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, await Rename(client, renamed));
        }

        await using var restarted = ConfigureMember();
        await restarted.StartAsync(Token);
        using var browser = Browser(restarted);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Original, renamed));
        await CheckAccount(browser, false, renamed, isOwner: false);
        browser.DefaultRequestHeaders.Authorization = LoginHeader(renamed, Original);
        using var form = new FormUrlEncodedContent([new("userId", "default_user")]);
        using var query = await browser.PostAsync("/api/history/query", form, Token);
        query.EnsureSuccessStatusCode();
        var records = await query.Content.ReadFromJsonAsync<HistoryRecordDto[]>(Token);
        Assert.AreEqual("member.txt", records!.Single().Text);
        Assert.AreEqual("member text", await browser.GetStringAsync("/file/member.txt?userId=default_user", Token));
        var history = Path.Combine(_host.Root, "server", "users", MemberId, "history");
        Assert.AreEqual(1, Directory.GetFiles(history, "member.txt", SearchOption.AllDirectories).Length);
        using var db = _host.OpenDatabase();
        Assert.AreEqual(MemberId, db.HistoryRecords.Single().UserId);
        Assert.AreEqual("owner", _host.Owner().UserName);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MigratedAndGeneratedCredentials_RequirePasswordChange(bool migrate)
    {
        if (migrate)
            File.WriteAllText(_host.LegacyPath, """{"AppSettings":{"UserName":"user","Password":"original"}}""");

        using var output = new StringWriter();
        await using var app = _host.Configure(output: output);
        await app.StartAsync(Token);
        using var browser = Browser(app);
        var lines = output.ToString().Split(Environment.NewLine);
        var userName = migrate ? "user" : lines[0]["Initial username: ".Length..];
        var password = migrate ? Original : lines[1]["Initial password: ".Length..];
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, password, userName));
        await CheckAccount(browser, true, userName);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Reset_BlocksAllBusinessUntilWebPasswordChange(bool pendingUpgrade)
    {
        File.WriteAllText(_host.LegacyPath, """{"AppSettings":{"UserName":"user","Password":"original"}}""");
        await using (var original = _host.Configure())
        {
            await original.StartAsync(Token);
            using var browser = Browser(original);
            if (!pendingUpgrade)
                await CompleteInitialChange(browser);
            await original.StopAsync(Token);
        }

        File.WriteAllText(Path.Combine(_host.Root, "reset-password"), "");
        using var output = new StringWriter();
        _host.Open(output: output);
        var (name, temporary) = StandaloneAccountResetTests.ReadCredentials(output.ToString());
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var client = Browser(app);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Login(client, pendingUpgrade ? Original : Replacement));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(client, temporary, name));
        await CheckAccount(client, true, name);
        Assert.AreEqual(HttpStatusCode.BadRequest, await Setup(client, temporary, name));
        client.DefaultRequestHeaders.Authorization = LoginHeader(name, temporary);
        await CheckPendingPermissions(client, canSync: false);

        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(client, Replacement, name));
        await CheckAccount(client, null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Login(client, temporary, name));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(client, Replacement, name));
        await CheckAccount(client, false, name);
        using var settings = await client.GetAsync("/api/account/history-settings", Token);
        Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode);
        client.DefaultRequestHeaders.Authorization = LoginHeader(name, Replacement);
        using var time = await client.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.OK, time.StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PendingPassword_OnlyMigratedCredentialsCanSync(bool migrated)
    {
        if (migrated)
            File.WriteAllText(_host.LegacyPath, """{"AppSettings":{"UserName":"user","Password":"original"}}""");
        else
            File.WriteAllText(_host.LegacyPath, """{"AppSettings":{"UserName":"unused","Password":"unused"}}""");

        if (migrated)
            _host.Open();
        else
            _host.Open("user", Original);
        await using var app = _host.Configure("other", "different");
        await app.StartAsync(Token);
        using var client = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(client));
        client.DefaultRequestHeaders.Authorization = Basic;
        await CheckAccount(client, true);
        await CheckPendingPermissions(client, migrated);

        using var logout = await client.DeleteAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.NoContent, logout.StatusCode);
        await CheckAccount(client, null);
    }

    private static AuthenticationHeaderValue LoginHeader(string name, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{password}")));

    private async Task CheckPendingPermissions(HttpClient client, bool canSync)
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, await Rename(client, "other"));
        using var settings = await client.GetAsync("/api/account/history-settings", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, settings.StatusCode);
        using var update = await client.PutAsJsonAsync("/api/account/history-settings", new { }, Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, update.StatusCode);
        using var statistics = await client.GetAsync("/api/history/statistics", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, statistics.StatusCode);
        using var clear = await client.DeleteAsync("/api/history/clear", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, clear.StatusCode);

        var expected = canSync ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        foreach (var path in new[] { "/api/time", "/api/version", "/api/capabilities", "/SyncClipboard.json" })
        {
            using var response = await client.GetAsync(path, Token);
            Assert.AreEqual(expected, response.StatusCode, path);
        }
        using var propfind = await client.SendAsync(new HttpRequestMessage(new HttpMethod("PROPFIND"), "/"), Token);
        Assert.AreEqual(expected, propfind.StatusCode);
        using var query = await client.PostAsync("/api/history/query", new FormUrlEncodedContent([]), Token);
        Assert.AreEqual(expected, query.StatusCode);
        using var negotiate = await client.PostAsync(SignalRConstants.HubPath + "/negotiate", null, Token);
        Assert.AreEqual(expected, negotiate.StatusCode);
        if (!canSync)
        {
            using var connect = await client.GetAsync(SignalRConstants.HubPath, Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, connect.StatusCode);
            using var folder = await client.SendAsync(new HttpRequestMessage(new HttpMethod("MKCOL"), "/file"), Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, folder.StatusCode);
            using var upload = await client.PutAsync("/file/test.txt", new StringContent("blocked"), Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, upload.StatusCode);
            using var clipboard = await client.PutAsJsonAsync("/SyncClipboard.json", new ProfileDto { Text = "blocked" }, Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, clipboard.StatusCode);
            var server = Path.Combine(_host.Root, "server");
            Assert.IsEmpty(Directory.EnumerateFiles(server, "test.txt", SearchOption.AllDirectories));
            Assert.IsEmpty(Directory.EnumerateFiles(server, "SyncClipboard.json", SearchOption.AllDirectories));
            using var db = _host.OpenDatabase();
            Assert.IsEmpty(db.HistoryRecords);
        }
    }

    [TestMethod]
    public async Task CrossOriginPreflight_DoesNotGrantWriteAccess()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var client = Browser(app);
        client.DefaultRequestHeaders.Clear();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/session");
        request.Headers.Add("Origin", "https://other.example");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", Header);
        using var response = await client.SendAsync(request, Token);
        Assert.DoesNotContain("Access-Control-Allow-Origin", response.Headers.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task TrustedProxy_UsesExternalHttpsForCookie()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var client = Browser(app);
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        using var response = await client.PostAsJsonAsync("/api/session", new { userName = "user", password = Original }, Token);
        var cookie = response.Headers.GetValues("Set-Cookie").Single();
        Assert.IsTrue(cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(cookie.Contains("; samesite=strict", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task TrustedProxy_CookieIsScopedToExternalPathAndClearedOnLogout()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        var cookies = new CookieContainer();
        using var client = Browser(app, cookies);
        client.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/sync");
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(client));
        Assert.AreEqual("/sync", cookies.GetAllCookies().Single().Path);
        Assert.IsEmpty(cookies.GetCookieHeader(new Uri(client.BaseAddress!, "/other/api/account")));

        // The proxy forwards the browser's cookie and strips /sync from the request path.
        var external = new Uri(client.BaseAddress!, "/sync/api/account");
        client.DefaultRequestHeaders.Add("Cookie", cookies.GetCookieHeader(external));
        await CheckAccount(client, true);
        using var logout = await client.DeleteAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.IsEmpty(cookies.GetCookieHeader(external));
        await CheckAccount(client, null);
    }

    [TestMethod]
    public async Task LoginAndLogout_RequireHeaderAndOnlyAffectCurrentBrowser()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        var cookies = new CookieContainer();
        using var first = Browser(app, cookies);
        using var second = Browser(app);
        await CheckAccount(first, null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Login(first, "wrong"));
        await CheckAccount(first, null);
        first.DefaultRequestHeaders.Remove(Header);
        using var incomplete = await first.PostAsJsonAsync("/api/session", new { userName = "user" }, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, incomplete.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, await Login(first));
        first.DefaultRequestHeaders.Add(Header, "0");
        Assert.AreEqual(HttpStatusCode.Forbidden, await Login(first));
        await CheckAccount(first, null);
        first.DefaultRequestHeaders.Remove(Header);
        first.DefaultRequestHeaders.Add(Header, "1");
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(first));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(second));
        first.DefaultRequestHeaders.Remove(Header);
        first.DefaultRequestHeaders.Add(Header, "0");
        using var forbidden = await first.DeleteAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, await Setup(first));
        await CheckAccount(first, true);
        first.DefaultRequestHeaders.Remove(Header);
        first.DefaultRequestHeaders.Add(Header, "1");
        using var copy = Browser(app);
        copy.DefaultRequestHeaders.Add("Cookie", cookies.GetCookieHeader(first.BaseAddress!));
        await CheckAccount(copy, true);
        using var logout = await first.DeleteAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.NoContent, logout.StatusCode);
        await CheckAccount(first, null);
        await CheckAccount(copy, null);
        await CheckAccount(second, true);
    }

    [TestMethod]
    public async Task SessionLimit_ReclaimsExpiredAndReplacedLoginsBeforeEvictingOldest()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        var clock = new Clock();
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        options.Get("WebCookie").TimeProvider = clock;
        using var oldest = Browser(app);
        using var second = Browser(app);
        using var expired = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(oldest));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(second));
        // Temporarily shorten one ticket to test reclaiming it out of creation order.
        options.Get("WebCookie").ExpireTimeSpan = TimeSpan.FromDays(1);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(expired));
        options.Get("WebCookie").ExpireTimeSpan = TimeSpan.FromDays(7);

        for (int i = 3; i < 32; i++)
        {
            using var browser = Browser(app);
            Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));
        }

        clock.Now = clock.Now.AddDays(2);
        await CheckAccount(expired, null);
        using var next = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(next));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(next));
        await CheckAccount(oldest, true);
        using var newest = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(newest));
        await CheckAccount(oldest, null);
        await CheckAccount(second, true);
        await CheckAccount(next, true);
        await CheckAccount(newest, true);
    }

    private void AddExistingUser()
    {
        using var db = _host.OpenDatabase();
        db.Users.Add(new()
        {
            UserId = "other",
            UserName = "taken",
            PasswordHash = _host.Owner().PasswordHash,
            PasswordChangeRequired = false
        });
        db.SaveChanges();
    }

    [TestMethod]
    public async Task PasswordValidation_ReportsSpecificErrorsAndAllowsRetry()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var browser = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));

        async Task CheckError(string path, object change, string code)
        {
            using var response = await browser.PutAsJsonAsync("/api/account/" + path, change, Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.AreEqual(code, error.GetProperty("code").GetString());
        }

        AddExistingUser();
        await CheckError("initial-credentials", new { userName = "taken", newPassword = Replacement }, "username_taken");
        var tooLong = new string('中', 5461);
        await CheckError("initial-credentials", new { userName = "user", newPassword = tooLong }, "credentials_too_long");
        await CheckError("initial-credentials", new { userName = "user", newPassword = " " }, "empty_password");
        await CheckError("initial-credentials", new { userName = "renamed", newPassword = Original }, "unchanged_password");
        await CheckAccount(browser, true);
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement));

        await CheckError("password", new { currentPassword = Replacement, newPassword = "" }, "empty_password");
        await CheckError("password", new { currentPassword = Replacement, newPassword = tooLong }, "credentials_too_long");
        await CheckError("password", new { currentPassword = Replacement, newPassword = Replacement }, "unchanged_password");
        await CheckAccount(browser, false);
        Assert.AreEqual(HttpStatusCode.NoContent, await ChangePassword(browser, Replacement, "next"));
    }

    [TestMethod]
    public async Task InitialPassword_BlocksWebOperationsUntilChangeAndNewLogin()
    {
        await using var app = _host.Configure("user", Original);
        app.MapGet("/settings", () => "settings").RequireAuthorization("WebCookie");
        app.MapPost("/shared", () => "saved").RequireAuthorization("BasicOrWebCookie");
        await app.StartAsync(Token);
        using var browser = Browser(app);
        using var other = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(other));
        await CheckAccount(browser, true);
        using var denied = await browser.GetAsync("/settings", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using var shared = await browser.PostAsync("/shared", null, Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, shared.StatusCode);
        using var basic = Browser(app);
        basic.DefaultRequestHeaders.Clear();
        basic.DefaultRequestHeaders.Authorization = Basic;
        using var deniedBasic = await basic.PostAsync("/shared", null, Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedBasic.StatusCode);
        browser.DefaultRequestHeaders.Authorization = Basic;
        using var mixed = await browser.PostAsync("/shared", null, Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, mixed.StatusCode);
        browser.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Forbidden, await ChangePassword(browser));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Setup(browser, Original));
        await CheckAccount(browser, true);
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser));
        await CheckAccount(browser, null);
        await CheckAccount(other, null);
        using var expired = await basic.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement));
        await CheckAccount(browser, false);
        Assert.AreEqual(HttpStatusCode.Forbidden, await Setup(browser, "third", "third"));
        using var rejected = await browser.PutAsJsonAsync("/api/account/password",
            new { currentPassword = "wrong", newPassword = "next" }, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.AreEqual("incorrect_current_password", error.GetProperty("code").GetString());
        using var settings = await browser.GetAsync("/settings", Token);
        Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode);
        using var saved = await browser.PostAsync("/shared", null, Token);
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
        browser.DefaultRequestHeaders.Authorization = Basic;
        using var invalidBasic = await browser.PostAsync("/shared", null, Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, invalidBasic.StatusCode);
        browser.DefaultRequestHeaders.Clear();
        using var forged = await browser.PostAsync("/shared", null, Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, forged.StatusCode);
    }

    [TestMethod]
    public async Task Rename_RequiresCompletedPasswordChangeAndOnlyAcceptsAValidName()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var browser = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));
        Assert.AreEqual(HttpStatusCode.Forbidden, await Rename(browser, "new"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement));
        browser.DefaultRequestHeaders.Remove(Header);
        Assert.AreEqual(HttpStatusCode.Forbidden, await Rename(browser, "new"));
        browser.DefaultRequestHeaders.Add(Header, "1");

        foreach (var name in new[] { " ", "a:b", "a\0b", "user" })
            Assert.AreEqual(HttpStatusCode.BadRequest, await Rename(browser, name));

        var extra = new { userName = "new", userId = "other" };
        using var rejected = await browser.PutAsJsonAsync("/api/account/username", extra, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
        AddExistingUser();
        Assert.AreEqual(HttpStatusCode.BadRequest, await Rename(browser, "taken"));
        await CheckAccount(browser, false);
        Assert.AreEqual("user", _host.Owner().UserName);
    }

    [TestMethod]
    public async Task UpgradedOwner_CanKeepTheOriginalNameButCannotReuseItAfterRenaming()
    {
        const string originalName = " old\u200B name ";
        var settings = new { AppSettings = new { UserName = originalName, Password = Original } };
        File.WriteAllText(_host.LegacyPath, JsonSerializer.Serialize(settings));
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var browser = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Original, originalName));
        foreach (var name in new[] { " user", "user ", "us\u200Cer" })
            Assert.AreEqual(HttpStatusCode.BadRequest, await Setup(browser, userName: name));

        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser, userName: originalName));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement, originalName));
        Assert.AreEqual(HttpStatusCode.NoContent, await Rename(browser, "new name"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement, "new name"));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Rename(browser, originalName));
        await CheckAccount(browser, false, "new name");
    }

    [TestMethod]
    public async Task Rename_CountsUnicodeCodePointsAndAllowsShorteningLegacyNames()
    {
        var legacy = new string('名', 65);
        var settings = new { AppSettings = new { UserName = legacy, Password = Original } };
        File.WriteAllText(_host.LegacyPath, JsonSerializer.Serialize(settings));
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var browser = Browser(app);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Original, legacy));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Setup(browser, userName: legacy + "a"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser, userName: legacy));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement, legacy));

        var limit = new string('名', 63) + "😀";
        Assert.AreEqual(HttpStatusCode.BadRequest, await Rename(browser, limit + "a"));
        await CheckAccount(browser, false, legacy);
        Assert.AreEqual(HttpStatusCode.NoContent, await Rename(browser, limit));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement, limit));
    }

    [TestMethod]
    public async Task Rename_RespectsCombinedBasicCredentialSize()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var browser = Browser(app);
        var password = new string('a', (16 * 1024) - 4);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser, password));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, password));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Rename(browser, "名字"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Rename(browser, "名A"));
    }

    [TestMethod]
    public async Task Rename_PreservesOwnerPasswordSettingsHistoryAndClipboardAcrossRestart()
    {
        const string name = "新用户";
        const string text = "clipboard before rename";
        string hash;
        await using (var app = _host.Configure("user", Original))
        {
            await app.StartAsync(Token);
            using var browser = Browser(app);
            using var other = Browser(app);
            await CompleteInitialChange(browser);
            Assert.AreEqual(HttpStatusCode.NoContent, await Login(other, Replacement));
            hash = _host.Owner().PasswordHash;
            using var db = _host.OpenDatabase();
            db.UserHistorySettings.Single().MaxSavedHistoryCount = 73;
            db.SaveChanges();

            using var basic = Browser(app);
            basic.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("user:replacement"u8));
            using var saved = await basic.PutAsJsonAsync("/SyncClipboard.json", new ProfileDto { Text = text }, Token);
            Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, await Rename(browser, name));
            await CheckAccount(browser, null);
            await CheckAccount(other, null);
            Assert.AreEqual(HttpStatusCode.Unauthorized, await Login(browser, Replacement));
            using var denied = await basic.GetAsync("/api/time", Token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement, name));
            await CheckAccount(browser, false, name);
        }

        await using var restarted = _host.Configure("user", Original);
        await restarted.StartAsync(Token);
        using var client = Browser(restarted);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(client, Replacement, name));
        await CheckAccount(client, false, name);
        var login = Encoding.UTF8.GetBytes($"{name}:{Replacement}");
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(login));
        var clipboard = await client.GetFromJsonAsync<ProfileDto>("/SyncClipboard.json", Token);
        Assert.AreEqual(text, clipboard?.Text);
        using var database = _host.OpenDatabase();
        var owner = database.Users.Single();
        Assert.AreEqual("default_user", owner.UserId);
        Assert.AreEqual(hash, owner.PasswordHash);
        Assert.AreEqual(73u, database.UserHistorySettings.Single(s => s.UserId == owner.UserId).MaxSavedHistoryCount);
        Assert.AreEqual(text, database.HistoryRecords.Single(r => r.UserId == owner.UserId).Text);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OwnerChange_RevokesConnectionsOnlyAfterSuccessfulWrite(bool reset)
    {
        await using var app = _host.Configure("user", Original);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapPost("/pending", (CancellationToken aborted) =>
        {
            started.SetResult();
            return Task.Delay(Timeout.Infinite, aborted);
        }).RequireAuthorization();
        await app.StartAsync(Token);
        using var browser = Browser(app);
        await CompleteInitialChange(browser);
        using var basic = Browser(app);
        basic.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("user:replacement"u8));
        var pending = basic.PostAsync("/pending", null, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = basic.DefaultRequestHeaders.Authorization.ToString()).Build();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await hub.StartAsync(Token);
        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_rename BEFORE UPDATE OF UserName ON Users
            BEGIN SELECT RAISE(ABORT, 'blocked'); END
            """);
        var checker = AuthenticationTestHost.Credentials(app);
        var version = checker.CredentialsChanged;
        if (reset)
            Assert.ThrowsExactly<SqliteException>(() => checker.ResetOwner(db, version));
        else
            Assert.AreEqual(HttpStatusCode.InternalServerError, await Rename(browser, "new"));
        Assert.AreEqual("user", _host.Owner().UserName);
        await CheckAccount(browser, false);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
        Assert.IsFalse(pending.IsCompleted);
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_rename");
        if (reset)
        {
            var (name, password) = checker.ResetOwner(db, version);
            await CheckAccount(browser, null);
            Assert.AreEqual(HttpStatusCode.Unauthorized, await Login(browser, Replacement));
            Assert.AreEqual(HttpStatusCode.Unauthorized, await Login(browser, password));
            Assert.AreEqual(HttpStatusCode.Unauthorized, await Login(browser, Replacement, name));
            Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, password, name));
            browser.DefaultRequestHeaders.Authorization = LoginHeader(name, password);
            await CheckPendingPermissions(browser, canSync: false);
        }
        else
            Assert.AreEqual(HttpStatusCode.NoContent, await Rename(browser, "new"));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Assert.ThrowsAsync<HttpRequestException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10), Token));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Reset_CannotOverwriteWebChangesMadeDuringConfirmation(bool rename)
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var browser = Browser(app);
        await CompleteInitialChange(browser);
        var checker = AuthenticationTestHost.Credentials(app);
        var version = checker.CredentialsChanged;
        var change = rename ? Rename(browser, "new") : ChangePassword(browser, Replacement, "changed");
        Assert.AreEqual(HttpStatusCode.NoContent, await change);
        using var db = _host.OpenDatabase();
        Assert.ThrowsExactly<InvalidOperationException>(() => checker.ResetOwner(db, version));
        Assert.IsTrue(checker.Check(rename ? "new" : "user", rename ? Replacement : "changed"));
    }

    [TestMethod]
    public async Task ConcurrentRenameAndPasswordChange_OnlyOneCommits()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var browser = Browser(app);
        using var other = Browser(app);
        await CompleteInitialChange(browser);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(other, Replacement));
        var results = await Task.WhenAll(Rename(browser, "new"), ChangePassword(other, Replacement, "changed"));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.NoContent, HttpStatusCode.Unauthorized }, results);
        var renamed = results[0] == HttpStatusCode.NoContent;
        var name = renamed ? "new" : "user";
        var password = renamed ? Replacement : "changed";
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, password, name));
        Assert.IsTrue(_host.Open().Check(name, password));
    }

    [TestMethod]
    public async Task BasicAndCookie_OnlyAuthenticateTheirOwnRoutes()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var client = Browser(app);
        client.DefaultRequestHeaders.Authorization = Basic;
        await CheckAccount(client, null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await ChangePassword(client));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Setup(client));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await Rename(client, "new"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(client));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "invalid");
        await CheckAccount(client, true);
        client.DefaultRequestHeaders.Authorization = null;
        foreach (var url in new[] { "/api/time", "/api/history/statistics", "/SyncClipboard.json", "/file/example" })
        {
            using var response = await client.GetAsync(url, Token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, url);
            Assert.AreEqual("Basic", response.Headers.WwwAuthenticate.Single().Scheme);
        }
        using var negotiate = await client.PostAsync(SignalRConstants.HubPath + "/negotiate", null, Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, negotiate.StatusCode);
    }

    [TestMethod]
    public async Task FailedSave_PreservesSessionsAndRestartRequiresNewLogin()
    {
        var cookies = new CookieContainer();
        await using (var app = _host.Configure("user", Original))
        {
            await app.StartAsync(Token);
            using var client = Browser(app, cookies);
            Assert.AreEqual(HttpStatusCode.NoContent, await Login(client));
            using var db = _host.OpenDatabase();
            db.Database.ExecuteSqlRaw("""
                CREATE TRIGGER reject_change BEFORE UPDATE ON Users
                BEGIN SELECT RAISE(ABORT, 'blocked'); END
                """);
            Assert.AreEqual(HttpStatusCode.InternalServerError, await Setup(client));
            await CheckAccount(client, true);
            client.DefaultRequestHeaders.Authorization = Basic;
            using var blocked = await client.GetAsync("/api/time", Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);
            db.Database.ExecuteSqlRaw("DROP TRIGGER reject_change");
            Assert.AreEqual(HttpStatusCode.NoContent, await Setup(client));
            Assert.AreEqual(HttpStatusCode.NoContent, await Login(client, Replacement));
        }

        await using var restarted = _host.Configure();
        await restarted.StartAsync(Token);
        using var browser = Browser(restarted, cookies);
        await CheckAccount(browser, null);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement));
        await CheckAccount(browser, false);
    }

    [TestMethod]
    public async Task SameHostInstances_DoNotOverwriteOrAcceptEachOthersCookies()
    {
        using var otherHost = new AuthenticationTestHost();
        await using var app = _host.Configure("user", Original);
        await using var other = otherHost.Configure("user", Original);
        await app.StartAsync(Token);
        await other.StartAsync(Token);
        var cookies = new CookieContainer();
        using var first = Browser(app, cookies);
        using var second = Browser(other, cookies);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(first));
        await CheckAccount(second, null);
        var ticket = cookies.GetAllCookies().Single();
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(second));
        var otherTicket = cookies.GetAllCookies().Single(c => c.Name != ticket.Name);
        using var replay = Browser(other);
        replay.DefaultRequestHeaders.Add("Cookie", $"{otherTicket.Name}={ticket.Value}");
        await CheckAccount(replay, null);
        await CheckAccount(first, true);
        await CheckAccount(second, true);
        using var logout = await first.DeleteAsync("/api/session", Token);
        await CheckAccount(first, null);
        await CheckAccount(second, true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task PendingSetup_UsesSessionCookieAndRegularLoginPersists()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        var cookies = new CookieContainer();
        using var browser = Browser(app, cookies);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));
        Assert.AreEqual(DateTime.MinValue, cookies.GetAllCookies().Single().Expires);
        Assert.AreEqual(HttpStatusCode.NoContent, await Setup(browser, userName: "updated"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement, "updated"));
        Assert.IsGreaterThan(DateTime.Now.AddDays(6), cookies.GetAllCookies().Single().Expires);
    }

    [TestMethod]
    public async Task Ticket_ExpiresAfterSevenDaysEvenWithActivity()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        var clock = new Clock();
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        options.Get("WebCookie").TimeProvider = clock;
        var cookies = new CookieContainer();
        using var browser = Browser(app, cookies);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser));
        var cookie = cookies.GetAllCookies().Single();
        Assert.IsTrue(cookie.HttpOnly);
        Assert.IsFalse(cookie.Secure);
        Assert.AreEqual("/", cookie.Path);
        using var tampered = Browser(app);
        tampered.DefaultRequestHeaders.Add("Cookie", $"{cookie.Name}={cookie.Value.Insert(12, "X")}");
        await CheckAccount(tampered, null);
        clock.Now = clock.Now.AddDays(6);
        await CheckAccount(browser, true);
        clock.Now = clock.Now.AddDays(2);
        await CheckAccount(browser, null);
    }
}
