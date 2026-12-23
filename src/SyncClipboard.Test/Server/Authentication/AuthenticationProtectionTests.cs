using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class AuthenticationProtectionTests
{
    private const string OwnerId = "default_user";
    private const string Forwarded = "192.0.2.10";
    private readonly AuthenticationTestHost _host = new();
    private readonly Clock _clock = new();
    private readonly CountingHasher _hasher = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(double seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    private sealed class CountingHasher : PasswordHasher<string>
    {
        public int Calls;
        public override PasswordVerificationResult VerifyHashedPassword(string user, string hash, string password)
        {
            Interlocked.Increment(ref Calls);
            return base.VerifyHashedPassword(user, hash, password);
        }
    }

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool migrated = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _host.Root });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton<IPasswordHasher<string>>(_hasher);
        if (migrated)
        {
            File.WriteAllText(_host.LegacyPath, """{"AppSettings":{"UserName":"owner","Password":"original"}}""");
            builder.Configuration.AddJsonFile(_host.LegacyPath);
            return Web.ConfigureStandalone(builder, _ => null);
        }
        return Web.ConfigureStandalone(builder, key => key switch
        {
            "SYNCCLIPBOARD_USERNAME" => "owner",
            "SYNCCLIPBOARD_PASSWORD" => "original",
            _ => null
        });
    }

    private static HttpClient Client(WebApplication app, string? forwarded = null)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        if (forwarded is not null)
            client.DefaultRequestHeaders.Add("X-Forwarded-For", forwarded);
        return client;
    }

    private static AuthenticationHeaderValue Basic(string password = "original", string name = "owner") =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{password}")));

    private Task<HttpResponseMessage> Login(HttpClient client, string userName = "owner", string password = "original") =>
        client.PostAsJsonAsync("/api/session", new { userName, password }, Token);

    private Task<HttpResponseMessage> Setup(HttpClient client, string newPassword = "new") =>
        client.PutAsJsonAsync("/api/account/initial-credentials", new { userName = "updated", newPassword }, Token);

    private Task<HttpResponseMessage> Change(HttpClient client, string currentPassword, string newPassword) =>
        client.PutAsJsonAsync("/api/account/password", new { currentPassword, newPassword }, Token);

    private static void Blocked(HttpResponseMessage response, int? seconds = 60)
    {
        using (response)
        {
            Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
            var delay = response.Headers.RetryAfter?.Delta;
            Assert.IsNotNull(delay);
            Assert.IsGreaterThan(TimeSpan.Zero, delay.Value);
            if (seconds.HasValue)
                Assert.AreEqual(TimeSpan.FromSeconds(seconds.Value), delay.Value);
            Assert.IsEmpty(response.Headers.WwwAuthenticate);
            Assert.DoesNotContain("Set-Cookie", response.Headers.Select(header => header.Key));
        }
    }

    private static void Expect(HttpStatusCode status, HttpResponseMessage response)
    {
        using (response)
            Assert.AreEqual(status, response.StatusCode);
    }

    // Seed earlier failures without computing hundreds of hashes. Exercise the boundary through Kestrel.
    private static void Seed(WebApplication app, IPAddress? ip, int count, string? userId = null)
    {
        var limiter = app.Services.GetRequiredService<AuthenticationFailureLimiter>();
        for (var i = 0; i < count; i++)
            Assert.IsFalse(limiter.Verify(ip, userId, () => false).Verified);
    }

    [TestMethod]
    public async Task Basic_ReusesOnlyMatchingCredentialsForFiveMinutesWithoutRenewal()
    {
        const string password = "密码:🔑 ";
        await using var app = Configure();
        await app.StartAsync(Token);
        using var browser = Client(app);
        Expect(HttpStatusCode.NoContent, await Login(browser));
        Expect(HttpStatusCode.NoContent, await Setup(browser, password));
        var before = _hasher.Calls;
        using var sync = Client(app);
        sync.DefaultRequestHeaders.Authorization = Basic(password, "updated");
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        Assert.AreEqual(before + 1, _hasher.Calls);

        sync.DefaultRequestHeaders.Authorization = Basic(password, "other");
        Expect(HttpStatusCode.Unauthorized, await sync.GetAsync("/api/time", Token));
        sync.DefaultRequestHeaders.Authorization = Basic(password.TrimEnd(), "updated");
        Expect(HttpStatusCode.Unauthorized, await sync.GetAsync("/api/time", Token));
        Expect(HttpStatusCode.Unauthorized, await sync.GetAsync("/api/time", Token));
        Assert.AreEqual(before + 3, _hasher.Calls);

        _clock.Advance(299);
        sync.DefaultRequestHeaders.Authorization = Basic(password, "updated");
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        Assert.AreEqual(before + 3, _hasher.Calls);
        _clock.Advance(1);
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        Assert.AreEqual(before + 4, _hasher.Calls);
    }

    [TestMethod]
    public async Task Basic_WebLoginAndPasswordChangeAlwaysVerifyAndCredentialChangesInvalidateReuse()
    {
        await using var app = Configure(migrated: true);
        await app.StartAsync(Token);
        using var sync = Client(app);
        sync.DefaultRequestHeaders.Authorization = Basic();
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        using var browser = Client(app);
        var before = _hasher.Calls;
        Expect(HttpStatusCode.NoContent, await Login(browser));
        Expect(HttpStatusCode.NoContent, await Setup(browser));
        Assert.AreEqual(before + 2, _hasher.Calls);
        Expect(HttpStatusCode.Unauthorized, await sync.GetAsync("/api/time", Token));
        sync.DefaultRequestHeaders.Authorization = Basic("new", "updated");
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        Expect(HttpStatusCode.NoContent, await Login(browser, "updated", "new"));
        Expect(HttpStatusCode.NoContent, await browser.PutAsJsonAsync("/api/account/username", new { userName = "renamed" }, Token));
        Expect(HttpStatusCode.Unauthorized, await sync.GetAsync("/api/time", Token));

        var afterRename = _hasher.Calls;
        sync.DefaultRequestHeaders.Authorization = Basic("new", "renamed");
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        Expect(HttpStatusCode.OK, await sync.GetAsync("/api/time", Token));
        Assert.AreEqual(afterRename + 1, _hasher.Calls);
        using var db = _host.OpenDatabase();
        var checker = AuthenticationTestHost.Credentials(app);
        checker.ResetOwner(db, checker.CredentialsChanged);
        Expect(HttpStatusCode.Unauthorized, await sync.GetAsync("/api/time", Token));
    }

    [TestMethod]
    public async Task ProxyWithoutForwardedAddress_SharesIpAcrossLoginsBasicAndPasswordChanges()
    {
        await using var app = Configure();
        await app.StartAsync(Token);
        using var browser = Client(app);
        using var sync = Client(app);
        Expect(HttpStatusCode.NoContent, await Login(browser));
        var hash = _host.Owner().PasswordHash;
        for (var i = 0; i < 119; i++)
            Expect(HttpStatusCode.Unauthorized, await Login(browser, "unknown"));

        Expect(HttpStatusCode.Unauthorized, await sync.GetAsync("/api/time", Token));
        sync.DefaultRequestHeaders.Authorization = Basic();
        Expect(HttpStatusCode.Forbidden, await sync.GetAsync("/api/time", Token));
        sync.DefaultRequestHeaders.Authorization = Basic("wrong");
        using var last = await sync.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, last.StatusCode);
        Assert.AreEqual("Basic", last.Headers.WwwAuthenticate.Single().Scheme);
        Assert.AreEqual(3, _hasher.Calls);

        sync.DefaultRequestHeaders.Authorization = Basic();
        Blocked(await Login(browser));
        Blocked(await Setup(browser));
        Blocked(await sync.SendAsync(new HttpRequestMessage(new HttpMethod("PROPFIND"), "/"), Token));
        Blocked(await sync.GetAsync("/api/history/statistics", Token));
        Blocked(await sync.GetAsync("/file/test.txt", Token));
        Expect(HttpStatusCode.OK, await browser.GetAsync("/api/account", Token));
        Assert.AreEqual(hash, _host.Owner().PasswordHash);
        Assert.IsTrue(_host.Owner().PasswordChangeRequired);
        _clock.Advance(12.25);
        Blocked(await sync.GetAsync("/SyncClipboard.json", Token), 48);
        Assert.AreEqual(3, _hasher.Calls);

        using var other = Client(app, Forwarded);
        Expect(HttpStatusCode.NoContent, await Login(other));
        _clock.Advance(47.75);
        Expect(HttpStatusCode.NoContent, await Setup(browser));
        Assert.AreEqual(5, _hasher.Calls);
    }

    [TestMethod]
    public async Task AccountLimit_SpansRenameAndSources_AndPreservesSessionUntilSuccessfulChange()
    {
        await using var app = Configure();
        await app.StartAsync(Token);
        using var browser = Client(app, Forwarded);
        using var other = Client(app);
        Expect(HttpStatusCode.NoContent, await Login(browser));
        Expect(HttpStatusCode.NoContent, await Setup(browser));
        Seed(app, IPAddress.Loopback, 98, OwnerId);
        Expect(HttpStatusCode.Unauthorized, await Login(other, "updated", "wrong"));
        Expect(HttpStatusCode.NoContent, await Login(browser, "updated", "new"));
        Expect(HttpStatusCode.NoContent, await browser.PutAsJsonAsync("/api/account/username", new { userName = "renamed" }, Token));
        Expect(HttpStatusCode.NoContent, await Login(browser, "renamed", "new"));
        Expect(HttpStatusCode.BadRequest, await Change(browser, "new", "new"));

        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_change BEFORE UPDATE ON Users BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        Expect(HttpStatusCode.InternalServerError, await Change(browser, "new", "next"));
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_change");
        Expect(HttpStatusCode.BadRequest, await Change(browser, "wrong", "next"));
        var calls = _hasher.Calls;
        Blocked(await Login(other, "renamed", "new"));
        Blocked(await Change(browser, "new", "next"));
        Expect(HttpStatusCode.Unauthorized, await Login(other, "owner"));
        Expect(HttpStatusCode.OK, await browser.GetAsync("/api/account/history-settings", Token));
        Assert.AreEqual(calls, _hasher.Calls);

        _clock.Advance(60);
        Expect(HttpStatusCode.NoContent, await Change(browser, "new", "next"));
        Expect(HttpStatusCode.Unauthorized, await Login(other, "renamed", "wrong"));
        Expect(HttpStatusCode.NoContent, await Login(other, "renamed", "next"));
        // 98 seeded failures and three failed logins on loopback survive the password change.
        Seed(app, IPAddress.Loopback, 100);
        _clock.Advance(61);
        Seed(app, IPAddress.Loopback, 99);
        Blocked(await Login(other, "renamed", "next"));
    }

    [TestMethod]
    public async Task Upgrade_SignalRNegotiationCountsAndReconnectIsBlockedButExistingSocketStillWorks()
    {
        await using var app = Configure(migrated: true);
        await app.StartAsync(Token);
        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = Basic().ToString()).Build();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = hub.On<ProfileDto>("RemoteProfileChanged", profile => received.TrySetResult(profile.Text));
        await hub.StartAsync(Token);

        Seed(app, IPAddress.Parse(Forwarded), 99, OwnerId);
        using var sync = Client(app);
        sync.DefaultRequestHeaders.Authorization = Basic("wrong");
        var negotiate = SignalRConstants.HubPath + "/negotiate";
        Expect(HttpStatusCode.Unauthorized, await sync.PostAsync(negotiate, null, Token));
        sync.DefaultRequestHeaders.Authorization = Basic();
        Blocked(await sync.PostAsync(negotiate, null, Token));
        Blocked(await sync.GetAsync(SignalRConstants.HubPath, Token));
        var context = app.Services.GetRequiredService<IHubContext<SyncClipboardHub, ISyncClipboardClient>>();
        await context.Clients.All.RemoteProfileChanged(new ProfileDto { Text = "still connected" });
        Assert.AreEqual("still connected", await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));

        await hub.StopAsync(Token);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => hub.StartAsync(Token));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, error.StatusCode);
        _clock.Advance(60);
        await hub.StartAsync(Token);
    }

    [TestMethod]
    public async Task EmbeddedReset_ClearsOnlyOwner_AndRestartClearsAllLimits()
    {
        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        var config = new ServerPara(0, _host.Root, false, "", "", true, path, false);
        WebApplication StartHost() => Web.ConfigureEmbedded(config,
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "original", new AppSettings(), false)));

        (string UserName, string Password) reset;
        await using (var app = StartHost())
        {
            await app.StartAsync(Token);
            using var client = Client(app);
            using var other = Client(app, Forwarded);
            Seed(app, IPAddress.Loopback, 120);
            Seed(app, IPAddress.Parse("192.0.2.1"), 100, OwnerId);
            Blocked(await Login(other), null);
            var checker = AuthenticationTestHost.Credentials(app);
            Assert.IsTrue(checker.Check("owner", "original"));
            Blocked(await Login(other), null);
            using var db = _host.OpenDatabase();
            reset = checker.ResetOwner(db, checker.CredentialsChanged);
            Blocked(await Login(client, reset.UserName, reset.Password), null);
            Expect(HttpStatusCode.NoContent, await Login(other, reset.UserName, reset.Password));
            Seed(app, IPAddress.Parse("192.0.2.2"), 100, OwnerId);
            Blocked(await Login(other, reset.UserName, reset.Password), null);
        }

        await using var restarted = StartHost();
        await restarted.StartAsync(Token);
        using var browser = Client(restarted);
        Expect(HttpStatusCode.NoContent, await Login(browser, reset.UserName, reset.Password));
    }

    [TestMethod]
    [TestCategory("PlatformLinux")]
    [TestCategory("PlatformMacOS")]
    public async Task UnixSocketWithoutSource_SharesLimitAndSeparatesForwardedAddress()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires a Unix domain socket.");

        await using var app = Configure();
        var path = Path.Combine(_host.Root, "proxy.sock");
        app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.ListenUnixSocket(path);
        await app.StartAsync(Token);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (_, token) =>
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
                return new NetworkStream(socket);
            }
        })
        { BaseAddress = new Uri("http://localhost") };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        Seed(app, null, 119);
        Expect(HttpStatusCode.Unauthorized, await Login(client, "unknown"));
        Blocked(await Login(client));
        client.DefaultRequestHeaders.Add("X-Forwarded-For", Forwarded);
        Expect(HttpStatusCode.NoContent, await Login(client));
    }
}
