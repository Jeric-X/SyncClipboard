using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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

    private async Task<HttpStatusCode> ChangePassword(HttpClient client, string currentPassword = Original)
    {
        var change = new { currentPassword, newPassword = Replacement };
        using var response = await client.PutAsJsonAsync("/api/account/password", change, Token);
        return response.StatusCode;
    }

    private async Task CheckAccount(HttpClient client, bool? pending, string userName = "user")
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
        Assert.AreEqual(2, account.EnumerateObject().Count());
        Assert.AreEqual(userName, account.GetProperty("userName").GetString());
        Assert.AreEqual(pending.Value, account.GetProperty("passwordChangeRequired").GetBoolean());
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
        first.DefaultRequestHeaders.Remove(Header);
        Assert.AreEqual(HttpStatusCode.Forbidden, await Login(first));
        await CheckAccount(first, null);
        first.DefaultRequestHeaders.Add(Header, "1");
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(first));
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(second));
        first.DefaultRequestHeaders.Remove(Header);
        first.DefaultRequestHeaders.Add(Header, "0");
        using var forbidden = await first.DeleteAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, await ChangePassword(first));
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
        using var permitted = await basic.PostAsync("/shared", null, Token);
        Assert.AreEqual(HttpStatusCode.OK, permitted.StatusCode);

        Assert.AreEqual(HttpStatusCode.Unauthorized, await ChangePassword(browser, "wrong"));
        await CheckAccount(browser, true);
        Assert.AreEqual(HttpStatusCode.NoContent, await ChangePassword(browser));
        await CheckAccount(browser, null);
        await CheckAccount(other, null);
        using var expired = await basic.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, await Login(browser, Replacement));
        await CheckAccount(browser, false);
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
    public async Task BasicAndCookie_OnlyAuthenticateTheirOwnRoutesAndShareRevocation()
    {
        await using var app = _host.Configure("user", Original);
        await app.StartAsync(Token);
        using var client = Browser(app);
        client.DefaultRequestHeaders.Authorization = Basic;
        await CheckAccount(client, null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await ChangePassword(client));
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
        var change = new { currentPassword = Original, newPassword = Replacement };
        using var denied = await client.PostAsJsonAsync("/api/password", change, Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = Basic;
        using var changed = await client.PostAsJsonAsync("/api/password", change, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
        await CheckAccount(client, null);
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
            Assert.AreEqual(HttpStatusCode.InternalServerError, await ChangePassword(client));
            await CheckAccount(client, true);
            db.Database.ExecuteSqlRaw("DROP TRIGGER reject_change");
            Assert.AreEqual(HttpStatusCode.NoContent, await ChangePassword(client));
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

    [TestMethod]
    public async Task DesktopHost_DoesNotExposeWebAuthentication()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        var config = new ServerPara(0, _host.Root, "user", Original, false, "", "", true, path, true, 0, 0, services);
        await using var app = await Web.StartAsync(config);
        using var browser = Browser(app);
        browser.DefaultRequestHeaders.Authorization = Basic;
        Assert.AreEqual(HttpStatusCode.NotFound, await Login(browser));
        Assert.AreEqual(HttpStatusCode.NotFound, await ChangePassword(browser));
        using var account = await browser.GetAsync("/api/account", Token);
        Assert.AreEqual(HttpStatusCode.NotFound, account.StatusCode);
        var swagger = await browser.GetStringAsync("/swagger/v1/swagger.json", Token);
        Assert.DoesNotContain("/api/session", swagger);
        Assert.DoesNotContain("/api/account", swagger);
    }
}
