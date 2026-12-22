using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Shared;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Headers;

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

    private WebApplication Configure()
    {
        var webRoot = Path.Combine(_host.Root, "install", "wwwroot");
        Directory.CreateDirectory(Path.Combine(webRoot, "assets"));
        File.WriteAllText(Path.Combine(webRoot, "index.html"), Index);
        File.WriteAllText(Path.Combine(webRoot, "assets", "app.js"), "app");
        var dataAssets = Directory.CreateDirectory(Path.Combine(_host.Root, "wwwroot", "assets"));
        File.WriteAllText(Path.Combine(dataAssets.FullName, "private.js"), "private");
        return _host.Configure("user", "original", webRoot: webRoot);
    }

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
        await using var app = Configure();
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

    [TestMethod]
    public async Task DesktopHost_KeepsBasicRootAndDoesNotServePages()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        var site = Directory.CreateDirectory(Path.Combine(_host.Root, "wwwroot"));
        File.WriteAllText(Path.Combine(site.FullName, "index.html"), Index);
        var config = new ServerPara(0, _host.Root, "user", "original", false, "", "", true, path, false, 0, 0, services);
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
