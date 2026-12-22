using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.UserServices.ServerService;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace SyncClipboard.Test.Server.WebUI;

[TestClass]
public class WebUIHostingTests
{
    private const string Index = """<base href="/" /><script src="./assets/app.js"></script>""";
    private readonly AuthenticationTestHost _host = new();
    private static readonly AuthenticationHeaderValue Basic = new("Basic", Convert.ToBase64String("user:original"u8));
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private string InstallSite()
    {
        var webRoot = Path.Combine(_host.Root, "install", "wwwroot");
        Directory.CreateDirectory(Path.Combine(webRoot, "assets"));
        File.WriteAllText(Path.Combine(webRoot, "index.html"), Index);
        File.WriteAllText(Path.Combine(webRoot, "assets", "app.js"), "app");
        var dataAssets = Directory.CreateDirectory(Path.Combine(_host.Root, "wwwroot", "assets"));
        File.WriteAllText(Path.Combine(dataAssets.FullName, "private.js"), "private");
        return webRoot;
    }

    private WebApplication Configure() => _host.Configure("user", "original", webRoot: InstallSite());

    [TestMethod]
    public async Task AnonymousPages_UseTheDeploymentBaseAndOnlyInstalledAssets()
    {
        await using var app = Configure();
        await app.StartAsync(Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var home = await client.GetAsync("/", Token);
        Assert.AreEqual(HttpStatusCode.OK, home.StatusCode);
        Assert.IsEmpty(home.Headers.WwwAuthenticate);
        Assert.AreEqual("text/html", home.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(Index, await home.Content.ReadAsStringAsync(Token));

        client.DefaultRequestHeaders.Accept.ParseAdd("text/html, */*;q=0.8");
        client.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/sync");
        foreach (var path in new[] { "/", "/login", "/settings/account", "/apiary/unknown" })
            Assert.AreEqual(Index.Replace("\"/\"", "\"/sync/\""), await client.GetStringAsync(path, Token), path);

        Assert.AreEqual("app", await client.GetStringAsync("/assets/app.js", Token));
        string[] missingFiles =
        [
            "/assets/missing", "/assets/private.js", "/missing.css", "/appsettings.json", "/settings/account/index.html"
        ];
        foreach (var path in missingFiles)
        {
            using var missing = await client.GetAsync(path, Token);
            Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode, path);
        }
    }

    [TestMethod]
    [DataRow(null, "/?lang=en")]
    [DataRow("/sync", "/sync/?lang=en")]
    public async Task Index_RedirectsToDeploymentRoot(string? prefix, string location)
    {
        await using var app = Configure();
        await app.StartAsync(Token);
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        if (prefix is not null)
            client.DefaultRequestHeaders.Add("X-Forwarded-Prefix", prefix);

        using var response = await client.GetAsync("/index.html?lang=en", Token);
        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        Assert.AreEqual(location, response.Headers.Location?.OriginalString);
    }

    [TestMethod]
    public async Task Fallback_LeavesNonNavigationAndProtocolResponsesIntact()
    {
        File.WriteAllText(_host.LegacyPath, """{"AppSettings":{"UserName":"user","Password":"original"}}""");
        await using var app = _host.Configure(webRoot: InstallSite());
        await app.StartAsync(Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var fetch = await client.GetAsync("/settings", Token);
        Assert.AreEqual(HttpStatusCode.NotFound, fetch.StatusCode);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        using var write = await client.PostAsync("/settings", null, Token);
        Assert.AreEqual(HttpStatusCode.NotFound, write.StatusCode);
        string[] unknownPaths =
        [
            "/API/missing", "/file/a/b", "/SyncClipboard.json/x", "/SyncClipboardHub/x", "/swagger/missing"
        ];
        foreach (var path in unknownPaths)
        {
            using var missing = await client.GetAsync(path, Token);
            Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode, path);
        }

        using var wrongMethod = await client.GetAsync("/api/session", Token);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);
        using var account = await client.GetAsync("/api/account", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, account.StatusCode);
        Assert.IsEmpty(account.Headers.WwwAuthenticate);

        var propfind = new HttpMethod("PROPFIND");
        using var anonymous = await client.SendAsync(new HttpRequestMessage(propfind, "/"), Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual("Basic", anonymous.Headers.WwwAuthenticate.Single().Scheme);
        client.DefaultRequestHeaders.Authorization = Basic;
        using var root = await client.SendAsync(new HttpRequestMessage(propfind, "/"), Token);
        Assert.AreEqual(HttpStatusCode.OK, root.StatusCode);
        using var sync = await client.GetAsync("/SyncClipboard.json", Token);
        Assert.AreEqual("application/json", sync.Content.Headers.ContentType?.MediaType);
        using var negotiate = await client.PostAsync("/SyncClipboardHub/negotiate", null, Token);
        Assert.AreEqual(HttpStatusCode.OK, negotiate.StatusCode);
    }

    private ServerPara EmbeddedConfig(IServiceProvider services)
    {
        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        return new ServerPara(0, _host.Root, "user", "original", false, "", "", true, path, false, 0, 0, services);
    }

    private async Task<HttpClient> LoginAsync(WebApplication app, string password)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await client.PostAsJsonAsync("/api/session", new { userName = "owner", password }, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
        return client;
    }

    [TestMethod]
    public async Task EmbeddedWebUI_UsesInstalledAssetsAndPersistsDatabaseCredentialsAndSettings()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var config = EmbeddedConfig(services);
        var webRoot = InstallSite();
        Directory.CreateDirectory(Path.Combine(_host.Root, "server", "data"));
        await using (var db = _host.OpenDatabase())
        {
            await db.Database.MigrateAsync(Token);
            var desktop = new ConfigBase(Path.Combine(_host.Root, "desktop.json"));
            desktop.SetConfig(ServerConfig.ConfigKey, new ServerConfig { UserName = "owner", Password = "initial" });
            var result = EmbeddedServerAccount.Initialize(db, desktop);
            Assert.AreEqual(EmbeddedAccountOrigin.Migrated, result.Origin);
            Assert.IsNull(result.TakeCredentials());
        }

        const string settingsPath = "/api/account/history-settings";
        await using (var app = await Web.StartWithWebUIAsync(config, webRoot))
        {
            using var client = await LoginAsync(app, "initial");
            client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("owner:initial"u8));
            using var sync = await client.GetAsync("/api/time", Token);
            Assert.AreEqual(HttpStatusCode.OK, sync.StatusCode);
            using var clear = await client.DeleteAsync("/api/history/clear", Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, clear.StatusCode);
            Assert.AreEqual(Index, await client.GetStringAsync("/", Token));
            Assert.AreEqual("app", await client.GetStringAsync("/assets/app.js", Token));
            using var missing = await client.GetAsync("/assets/private.js", Token);
            Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            using var blocked = await client.GetAsync(settingsPath, Token);
            Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);

            var change = new { currentPassword = "initial", newPassword = "replacement" };
            using var changed = await client.PutAsJsonAsync("/api/account/password", change, Token);
            Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
            using var browser = await LoginAsync(app, "replacement");
            var settings = new UserHistorySettings
            {
                MaxSavedHistoryCount = 23,
                HistoryRetentionMinutes = 90,
                ProtectTaggedRecords = false,
                ProtectTitledRecords = true
            };
            using var saved = await browser.PutAsJsonAsync(settingsPath, settings, Token);
            Assert.AreEqual(HttpStatusCode.NoContent, saved.StatusCode);
            await app.StopAsync(Token);
        }

        await using var restarted = await Web.StartWithWebUIAsync(config, webRoot);
        using var session = await LoginAsync(restarted, "replacement");
        var stored = await session.GetFromJsonAsync<UserHistorySettings>(settingsPath, Token);
        Assert.IsNotNull(stored);
        Assert.AreEqual(23u, stored.MaxSavedHistoryCount);
        Assert.AreEqual(90u, stored.HistoryRetentionMinutes);
        Assert.IsFalse(stored.ProtectTaggedRecords);
        Assert.IsTrue(stored.ProtectTitledRecords);

        session.DefaultRequestHeaders.Authorization = Basic;
        using var legacy = await session.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, legacy.StatusCode);
    }

    [TestMethod]
    public async Task EmbeddedWebUI_GeneratedCredentialsRequirePasswordChangeBeforeSync()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var config = EmbeddedConfig(services);
        Directory.CreateDirectory(Path.Combine(_host.Root, "server", "data"));
        var desktop = new ConfigBase(Path.Combine(_host.Root, "desktop.json"));
        await using var db = _host.OpenDatabase();
        await db.Database.MigrateAsync(Token);
        var credentials = EmbeddedServerAccount.Initialize(db, desktop).TakeCredentials();
        Assert.IsNotNull(credentials);
        var (userName, password) = credentials.Value;
        await using var app = await Web.StartWithWebUIAsync(config, InstallSite());
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await client.PostAsJsonAsync("/api/session", new { userName, password }, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}")));
        using var blocked = await client.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);
        var change = new { currentPassword = password, newPassword = "replacement" };
        using var changed = await client.PutAsJsonAsync("/api/account/password", change, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:replacement")));
        using var sync = await client.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.OK, sync.StatusCode);
    }

    [TestMethod]
    public async Task DesktopHost_KeepsBasicRootAndDoesNotServePages()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var config = EmbeddedConfig(services);
        var site = Directory.CreateDirectory(Path.Combine(_host.Root, "wwwroot"));
        File.WriteAllText(Path.Combine(site.FullName, "index.html"), Index);
        await using var app = await Web.StartAsync(config);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        using var anonymous = await client.GetAsync("/", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = Basic;
        Assert.AreEqual("Server is running.", await client.GetStringAsync("/", Token));
        using var settings = await client.GetAsync("/settings", Token);
        Assert.AreEqual(HttpStatusCode.NotFound, settings.StatusCode);
    }
}
