using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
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
    // Sort before the owner so a switch to the owner encounters its busy lock second.
    private const string MemberId = "account-21";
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
        public Action? OnVerify { get; set; }

        public override PasswordVerificationResult VerifyHashedPassword(string user, string hash, string password)
        {
            Interlocked.Increment(ref Calls);
            OnVerify?.Invoke();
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

    private Task<HttpResponseMessage> Rename(HttpClient client, string userName) =>
        client.PutAsJsonAsync("/api/account/username", new { userName }, Token);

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

    private WebApplication ConfigureAccounts(bool embedded = false, bool pending = false)
    {
        _host.Open("owner", "original");
        using var db = _host.OpenDatabase();
        db.Users.Single().PasswordChangeRequired = false;
        var member = new UserEntity
        {
            UserId = MemberId,
            UserName = "member",
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword("member", "secret"),
            PasswordChangeRequired = pending
        };
        db.Users.Add(member);
        db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = MemberId });
        db.SaveChanges();

        WebApplication app;
        if (embedded)
        {
            var path = Path.Combine(_host.Root, "embedded.json");
            File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
            app = Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false), _ => { });
        }
        else
        {
            app = Configure();
        }
        // Only the isolated test host loads a second account.
        AuthenticationTestHost.Credentials(app).AddAccount(member);
        return app;
    }

    private static HubConnection Hub(WebApplication app, AuthenticationHeaderValue header) =>
        new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = header.ToString()).Build();

    [TestMethod]
    [DataRow("rename", false)]
    [DataRow("password", false)]
    [DataRow("rename", true)]
    [DataRow("password", true)]
    [DataRow("reset", true)]
    public async Task CredentialChange_RevokesOnlyTargetSessionsRequestsAndHubs(string action, bool embedded)
    {
        var reset = action == "reset";
        var (targetName, targetPassword) = reset ? ("owner", "original") : ("member", "secret");
        var (otherName, otherPassword) = reset ? ("member", "secret") : ("owner", "original");
        await using var app = ConfigureAccounts(embedded);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/pending", (CancellationToken aborted) =>
        {
            started.SetResult();
            return Task.Delay(Timeout.Infinite, aborted);
        }).RequireAuthorization();
        await app.StartAsync(Token);
        using var editor = Client(app);
        using var oldSession = Client(app);
        using var survivor = Client(app);
        Expect(HttpStatusCode.NoContent, await Login(editor, targetName, targetPassword));
        Expect(HttpStatusCode.NoContent, await Login(oldSession, targetName, targetPassword));
        Expect(HttpStatusCode.NoContent, await Login(survivor, otherName, otherPassword));

        using var oldSync = Client(app);
        using var otherSync = Client(app);
        var oldHeader = Basic(targetPassword, targetName);
        var otherHeader = Basic(otherPassword, otherName);
        oldSync.DefaultRequestHeaders.Authorization = oldHeader;
        otherSync.DefaultRequestHeaders.Authorization = otherHeader;
        await using var oldHub = Hub(app, oldHeader);
        await using var otherHub = Hub(app, otherHeader);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oldHub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = otherHub.On<ProfileDto>("RemoteProfileChanged", p => received.TrySetResult(p.Text));
        await oldHub.StartAsync(Token);
        await otherHub.StartAsync(Token);
        var pending = oldSync.GetAsync("/pending", Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        var checker = AuthenticationTestHost.Credentials(app);
        var ownerVersion = checker.CredentialsChanged;
        if (reset)
        {
            using var db = _host.OpenDatabase();
            var (name, password) = checker.ResetOwner(db, ownerVersion);
            Expect(HttpStatusCode.NoContent, await Login(editor, name, password));
        }
        else
        {
            if (action == "rename")
                Expect(HttpStatusCode.NoContent, await Rename(editor, "renamed"));
            else
                Expect(HttpStatusCode.NoContent, await Change(editor, "secret", "changed"));
            Assert.IsFalse(ownerVersion.IsCancellationRequested);
            var (name, password) = action == "rename" ? ("renamed", "secret") : ("member", "changed");
            Expect(HttpStatusCode.NoContent, await Login(editor, name, password));
        }

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Assert.ThrowsAsync<HttpRequestException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Expect(HttpStatusCode.Unauthorized, await oldSession.GetAsync("/api/account", Token));
        Expect(HttpStatusCode.Unauthorized, await oldSync.GetAsync("/api/time", Token));
        Expect(HttpStatusCode.OK, await survivor.GetAsync("/api/account", Token));
        var calls = _hasher.Calls;
        Expect(HttpStatusCode.OK, await otherSync.GetAsync("/api/time", Token));
        if (!embedded)
            Assert.AreEqual(calls, _hasher.Calls);
        var context = app.Services.GetRequiredService<IHubContext<SyncClipboardHub, ISyncClipboardClient>>();
        await context.Clients.User(reset ? MemberId : OwnerId).RemoteProfileChanged(new ProfileDto { Text = "still connected" });
        Assert.AreEqual("still connected", await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));
    }

    [TestMethod]
    public async Task SwitchDuringOwnerReset_DoesNotBlockOtherMemberRequestsOrReplaceTheSession()
    {
        await using var app = ConfigureAccounts(embedded: true);
        await app.StartAsync(Token);
        using var browser = Client(app);
        using var sync = Client(app);
        sync.DefaultRequestHeaders.Authorization = Basic("secret", "member");
        Expect(HttpStatusCode.NoContent, await Login(browser, "member", "secret"));

        // Pause inside the actual write, without relying on timing or locking another database connection.
        using var db = _host.OpenDatabase();
        db.Database.OpenConnection();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        connection.CreateFunction("pause_reset", () =>
        {
            writing.SetResult();
            return release.Wait(TimeSpan.FromSeconds(20), Token);
        });
        db.Database.ExecuteSqlRaw("""
            CREATE TEMP TRIGGER pause_owner BEFORE UPDATE ON Users
            BEGIN SELECT pause_reset(); END
            """);
        var checker = AuthenticationTestHost.Credentials(app);
        var version = checker.CredentialsChanged;
        var owner = checker.Authenticate(IPAddress.Loopback, "owner", "original").Account!;
        var member = checker.Authenticate(IPAddress.Loopback, "member", "secret").Account!;
        var now = DateTimeOffset.UtcNow;
        var session = checker.StartWebSession(member, null, null, now, now.AddDays(1), 6, Token);
        Assert.IsNotNull(session);

        // The owner password was verified before the reset started, but the session has not been issued yet.
        var reset = Task.Run(() => checker.ResetOwner(db, version), Token);
        var switching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> switchLogin = Task.Run(async () =>
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            switching.SetResult();
            return checker.StartWebSession(owner, member.UserId, session, now, now.AddDays(1), 8, Token);
        }, Token);
        try
        {
            await switching.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            using var other = Client(app);
            var requests = Task.WhenAll(browser.GetAsync("/api/account", Token), sync.GetAsync("/api/time", Token),
                Login(other, "member", "secret"));
            var responses = await requests.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Expect(HttpStatusCode.OK, responses[0]);
            Expect(HttpStatusCode.OK, responses[1]);
            Expect(HttpStatusCode.NoContent, responses[2]);
            Assert.IsFalse(reset.IsCompleted);
            Assert.IsFalse(switchLogin.IsCompleted);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(reset, switchLogin);
        }
        Assert.IsNull(await switchLogin);
        Assert.IsFalse(checker.GetWebSessionRevocation(member.UserId, member.VersionId, session, now).IsCancellationRequested);
    }

    [TestMethod]
    public async Task MemberSetup_ConflictPreservesBothSessions_SuccessAndLogoutAreScoped()
    {
        await using var app = ConfigureAccounts(pending: true);
        await app.StartAsync(Token);
        using var owner = Client(app);
        using var member = Client(app);
        using var second = Client(app);
        Expect(HttpStatusCode.NoContent, await Login(owner));
        Expect(HttpStatusCode.NoContent, await Login(member, "member", "secret"));
        Expect(HttpStatusCode.NoContent, await Login(second, "member", "secret"));
        var conflict = new { userName = "owner", newPassword = "new" };
        Expect(HttpStatusCode.BadRequest, await member.PutAsJsonAsync("/api/account/initial-credentials", conflict, Token));
        Expect(HttpStatusCode.OK, await second.GetAsync("/api/account", Token));
        Expect(HttpStatusCode.NoContent, await Setup(member));
        Expect(HttpStatusCode.Unauthorized, await second.GetAsync("/api/account", Token));
        Expect(HttpStatusCode.Unauthorized, await Login(second, "member", "secret"));
        Expect(HttpStatusCode.NoContent, await Login(member, "updated", "new"));
        Expect(HttpStatusCode.NoContent, await Login(second, "updated", "new"));
        Expect(HttpStatusCode.NoContent, await member.DeleteAsync("/api/session", Token));
        Expect(HttpStatusCode.OK, await second.GetAsync("/api/account", Token));
        Expect(HttpStatusCode.OK, await owner.GetAsync("/api/account", Token));
    }

    [TestMethod]
    public async Task StandaloneOwnerRecovery_MemberCanReconnectAfterRestart()
    {
        await using (var app = ConfigureAccounts())
        {
            await app.StartAsync(Token);
            using var client = Client(app);
            Expect(HttpStatusCode.NoContent, await Login(client, "member", "secret"));
        }

        File.WriteAllText(Path.Combine(_host.Root, "reset-password"), "");
        await using var restarted = _host.Configure();
        using var db = _host.OpenDatabase();
        AuthenticationTestHost.Credentials(restarted).AddAccount(db.Users.Single(user => user.UserId == MemberId));
        await restarted.StartAsync(Token);
        using var browser = Client(restarted);
        Expect(HttpStatusCode.Unauthorized, await Login(browser));
        Expect(HttpStatusCode.NoContent, await Login(browser, "member", "secret"));
        await using var hub = Hub(restarted, Basic("secret", "member"));
        await hub.StartAsync(Token);
    }

    [TestMethod]
    public async Task CanceledAccountSwitch_PreservesPreviousSessionAndDoesNotEvictFromFullAccount()
    {
        await using var app = ConfigureAccounts();
        app.Use(async (context, next) =>
        {
            if (!context.Request.Headers.ContainsKey("X-Cancel-During-Verification"))
            {
                await next();
                return;
            }

            // Simulate a disconnect during verification without racing the network or losing the response.
            using var aborted = new CancellationTokenSource();
            context.RequestAborted = aborted.Token;
            _hasher.OnVerify = aborted.Cancel;
            try
            {
                await next();
            }
            catch (OperationCanceledException) when (aborted.IsCancellationRequested)
            {
                context.Response.StatusCode = 499;
            }
            finally
            {
                _hasher.OnVerify = null;
            }
        });
        await app.StartAsync(Token);
        using var owner = Client(app);
        using var first = Client(app);
        Expect(HttpStatusCode.NoContent, await Login(owner));
        Expect(HttpStatusCode.NoContent, await Login(first, "member", "secret"));
        for (var i = 1; i < 32; i++)
        {
            using var next = Client(app);
            Expect(HttpStatusCode.NoContent, await Login(next, "member", "secret"));
        }

        owner.DefaultRequestHeaders.Add("X-Cancel-During-Verification", "1");
        Expect((HttpStatusCode)499, await Login(owner, "member", "secret"));
        owner.DefaultRequestHeaders.Remove("X-Cancel-During-Verification");
        Expect(HttpStatusCode.OK, await owner.GetAsync("/api/account", Token));
        Expect(HttpStatusCode.OK, await first.GetAsync("/api/account", Token));

        using var extra = Client(app);
        Expect(HttpStatusCode.NoContent, await Login(extra, "member", "secret"));
        Expect(HttpStatusCode.Unauthorized, await first.GetAsync("/api/account", Token));
        Expect(HttpStatusCode.OK, await owner.GetAsync("/api/account", Token));
    }

    [TestMethod]
    public async Task AccountFailures_FollowIdAcrossRenameAndNameReuse_WhileIpLimitIsShared()
    {
        await using var app = ConfigureAccounts();
        await app.StartAsync(Token);
        using var member = Client(app);
        using var owner = Client(app);
        using var otherIp = Client(app, Forwarded);
        Expect(HttpStatusCode.NoContent, await Login(member, "member", "secret"));
        Expect(HttpStatusCode.NoContent, await Login(owner));
        Seed(app, IPAddress.Loopback, 99, MemberId);
        Expect(HttpStatusCode.Unauthorized, await Login(otherIp, "member", "wrong"));
        Expect(HttpStatusCode.NoContent, await Rename(member, "renamed"));
        Blocked(await Login(member, "renamed", "secret"));
        Expect(HttpStatusCode.NoContent, await Rename(owner, "member"));
        Expect(HttpStatusCode.NoContent, await Login(owner, "member", "original"));
        Expect(HttpStatusCode.NoContent, await Change(owner, "original", "changed"));
        Blocked(await Login(otherIp, "renamed", "secret"));
        Seed(app, IPAddress.Loopback, 21);
        Blocked(await Login(owner, "member", "changed"));
        Expect(HttpStatusCode.NoContent, await Login(otherIp, "member", "changed"));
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
        Expect(HttpStatusCode.NoContent, await Rename(browser, "renamed"));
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
        Expect(HttpStatusCode.NoContent, await Rename(browser, "renamed"));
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
        await using var hub = Hub(app, Basic());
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
