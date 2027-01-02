using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class UserStateTests
{
    private const string Member = "member";
    private const string Owner = HistoryService.HARD_CODED_USER_ID;
    private const string Target = "/api/users/" + Member + "/storage";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly AuthenticationTestHost _host = new();
    private ClaimsPrincipal _actor = null!;
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool embedded)
    {
        if (!embedded)
            return _host.Configure("owner", "secret");

        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        return Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false),
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "secret", new AppSettings(), false)));
    }

    private static UserEntity AddMember(ServerDbContext db, string id, UserState state = UserState.Enabled)
    {
        var user = new UserEntity
        {
            UserId = id,
            UserName = id,
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword(id, "secret"),
            PasswordChangeRequired = false,
            State = state
        };
        db.Users.Add(user);
        db.UserHistorySettings.Add(new() { UserId = id });
        db.UserStorageQuotas.Add(new() { UserId = id, UsedBytes = 0 });
        db.SaveChanges();
        return user;
    }

    private WebApplication Prepare(bool embedded)
    {
        using (var setup = (IDisposable)Configure(embedded))
        using (var db = _host.OpenDatabase())
        {
            Assert.IsFalse(db.Database.HasPendingModelChanges());
            db.Users.Single().PasswordChangeRequired = false;
            AddMember(db, Member);
        }

        return ConfigureWithActor(embedded);
    }

    private WebApplication ConfigureWithActor(bool embedded)
    {
        var app = Configure(embedded);
        app.MapGet("/actor", (ClaimsPrincipal user) => { _actor = user; }).RequireAuthorization(WebAuthentication.Cookie);
        return app;
    }

    private async Task<HttpClient> Login(WebApplication app, string userName = "owner", string password = "secret")
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await client.PostAsJsonAsync("/api/session", new { userName, password }, Token);
        login.EnsureSuccessStatusCode();
        if (userName == "owner")
            (await client.GetAsync("/actor", Token)).EnsureSuccessStatusCode();
        return client;
    }

    private static string Version(WebApplication app, string id = Member) =>
        AuthenticationTestHost.Credentials(app).GetAccountVersion(id) ?? throw new AssertFailedException("Missing account");

    private string Change(WebApplication app, string version, UserState state, string id = Member) =>
        app.Services.GetRequiredService<UserStateService>().ChangeState(_actor, id, version, state, Token);

    private async Task Until(Func<bool> ready)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Timeout);
        while (!ready())
            await Task.Delay(20, timeout.Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Disable_RevokesSessionsAndHub_RestoreRequiresFreshLogin(bool embedded)
    {
        await using var app = Prepare(embedded);
        await app.StartAsync(Token);
        using var owner = await Login(app);
        using var member = await Login(app, Member);
        var original = Version(app);
        var ownerId = _host.Owner().UserId;
        Assert.AreEqual(403, Assert.Throws<UserManagementException>(() =>
            Change(app, Version(app, ownerId), UserState.Disabled, ownerId)).Status);

        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(member.BaseAddress!, SignalRConstants.HubPath),
            options => options.Headers["Authorization"] = "Basic " + Convert.ToBase64String("member:secret"u8)).Build();
        await hub.StartAsync(Token);
        var disabled = Change(app, original, UserState.Disabled);
        await Until(() => hub.State == HubConnectionState.Disconnected);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/session", Token)).StatusCode);
        Assert.AreEqual(412, Assert.Throws<UserManagementException>(() => Change(app, original, UserState.Enabled)).Status);
        Assert.IsNull(AuthenticationTestHost.Credentials(app).Authenticate(null, Member, "secret").Account);

        Change(app, disabled, UserState.Enabled);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/session", Token)).StatusCode);
        using var fresh = await Login(app, Member);
        Assert.AreEqual(HttpStatusCode.OK, (await fresh.GetAsync("/api/session", Token)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await owner.GetAsync("/api/session", Token)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Disable_AbortsPendingPasswordChangeAndSurvivesRestart(bool embedded)
    {
        string beforeRestart;
        await using (var app = Prepare(embedded))
        {
            var editing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Use(async (http, next) =>
            {
                if (http.Request.Path == "/api/credentials/password")
                {
                    editing.TrySetResult();
                    await Task.Delay(Timeout, http.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (http.RequestAborted.IsCancellationRequested)
                        aborted.TrySetResult();
                    return;
                }
                await next(http);
            });
            await app.StartAsync(Token);
            using var owner = await Login(app);
            using var member = await Login(app, Member);
            var original = Version(app);
            var request = member.PutAsJsonAsync("/api/credentials/password",
                new { currentPassword = "secret", newPassword = "new" }, Token);
            await editing.Task.WaitAsync(Timeout, Token);
            beforeRestart = Change(app, original, UserState.Disabled);
            await aborted.Task.WaitAsync(Timeout, Token);
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await using var restarted = ConfigureWithActor(embedded);
        await restarted.StartAsync(Token);
        using var admin = await Login(restarted);
        using var accounts = _host.OpenDatabase();
        var disabled = accounts.Users.Single(u => u.UserId == Member);
        Assert.AreEqual(UserState.Disabled, disabled.State);
        Assert.IsNull(AuthenticationTestHost.Credentials(restarted).Authenticate(null, Member, "secret").Account);
        Assert.AreEqual(412, Assert.Throws<UserManagementException>(() =>
            Change(restarted, beforeRestart, UserState.Enabled)).Status);
        Change(restarted, Version(restarted), UserState.Enabled);
        using var fresh = await Login(restarted, Member);
        Assert.AreEqual(HttpStatusCode.OK, (await fresh.GetAsync("/api/session", Token)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RenameAfterPasswordRequestAuthenticated_ReturnsUnauthorizedWithoutDisconnecting(bool embedded)
    {
        await using var app = Prepare(embedded);
        var authenticated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        var events = options.Get(WebAuthentication.Cookie).Events;
        var validate = events.OnValidatePrincipal;
        events.OnValidatePrincipal = async context =>
        {
            await validate(context);
            if (context.Request.Path == "/api/credentials/password")
            {
                authenticated.TrySetResult();
                await resume.Task.WaitAsync(Timeout, Token);
            }
        };

        await app.StartAsync(Token);
        using var member = await Login(app, Member);
        using var other = await Login(app, Member);
        var password = member.PutAsJsonAsync("/api/credentials/password",
            new { currentPassword = "secret", newPassword = "changed" }, Token);
        await authenticated.Task.WaitAsync(Timeout, Token);
        using var rename = await other.PutAsJsonAsync("/api/credentials/username", new { userName = "renamed" }, Token);
        resume.TrySetResult();
        rename.EnsureSuccessStatusCode();
        using var response = await password.WaitAsync(Timeout, Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PasswordChange_RejectsStaleDisableAndLogoutRevokesManagementAccess(bool embedded)
    {
        await using var app = Prepare(embedded);
        await app.StartAsync(Token);
        using var owner = await Login(app);
        using var member = await Login(app, Member);
        var original = Version(app);
        using var changed = await member.PutAsJsonAsync("/api/credentials/password",
            new { currentPassword = "secret", newPassword = "changed" }, Token);
        changed.EnsureSuccessStatusCode();
        Assert.AreEqual(412, Assert.Throws<UserManagementException>(() => Change(app, original, UserState.Disabled)).Status);

        using var fresh = await Login(app, Member, "changed");
        using var logout = await owner.DeleteAsync("/api/session", Token);
        logout.EnsureSuccessStatusCode();
        var latest = Version(app);
        Assert.AreEqual(401, Assert.Throws<UserManagementException>(() => Change(app, latest, UserState.Disabled)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await fresh.GetAsync("/api/session", Token)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedDeletion_BlocksQuotaAndRestoreUntilRetryReleasesId(bool embedded)
    {
        await using var app = Prepare(embedded);
        await app.StartAsync(Token);
        using var owner = await Login(app);
        using var db = _host.OpenDatabase();
        Assert.AreEqual(409, Assert.Throws<UserManagementException>(() =>
            Change(app, Version(app), UserState.Deleting)).Status);
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER fail_delete BEFORE DELETE ON Users WHEN OLD.UserId = 'member'
            BEGIN SELECT RAISE(ABORT, 'blocked'); END;
            """);
        var disabled = Change(app, Version(app), UserState.Disabled);
        var pending = Change(app, disabled, UserState.Deleting);
        await Until(() => Version(app) != pending);
        Assert.AreEqual(UserState.DeletionFailed, db.Users.Single(u => u.UserId == Member).State);
        Assert.AreEqual(409, Assert.Throws<UserManagementException>(() =>
            Change(app, Version(app), UserState.Enabled)).Status);

        var limits = new UserQuotaOverrides(2048, 10);
        using var update = await owner.PutAsJsonAsync(Target + "/limits", limits, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, update.StatusCode);
        using var scan = await owner.PostAsJsonAsync(Target + "/recalculate", new { }, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, scan.StatusCode);
        Assert.IsNull(db.UserStorageQuotas.AsNoTracking().Single(q => q.UserId == Member).MaxStorageBytes);
        owner.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{Version(app, Owner)}\"");
        using var other = await owner.PutAsJsonAsync($"/api/users/{Owner}/storage/limits", limits, Token);
        Assert.AreEqual(HttpStatusCode.OK, other.StatusCode);

        db.Database.ExecuteSqlRaw("DROP TRIGGER fail_delete");
        Change(app, Version(app), UserState.Deleting);
        await Until(() => !db.Users.Any(u => u.UserId == Member));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QuotaTracking_UsesDeclaredTargetAndAuditsAccountManagementSeparately(bool embedded)
    {
        await using (var app = Prepare(embedded))
        {
            app.MapGet("/quota/{accountId}", (string accountId) => accountId)
                .WithMetadata(new TrackTargetUserAttribute("accountId")).RequireAuthorization(WebAuthentication.Cookie);
            app.MapGet("/lookup/{userId}", (string userId) => userId).RequireAuthorization(WebAuthentication.Cookie);
            await app.StartAsync(Token);
            using var owner = await Login(app);
            Assert.AreEqual(HttpStatusCode.NotFound, (await owner.GetAsync("/quota/missing", Token)).StatusCode);
            Assert.AreEqual("missing", await owner.GetStringAsync("/lookup/missing", Token));
            Assert.AreEqual(Member, await owner.GetStringAsync("/quota/" + Member, Token));
            Assert.AreEqual(HttpStatusCode.OK, (await owner.GetAsync(Target, Token)).StatusCode);

            var disabled = Change(app, Version(app), UserState.Disabled);
            owner.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{disabled}\"");
            using var deletion = await owner.DeleteAsync("/api/users/" + Member, Token);
            Assert.AreEqual(HttpStatusCode.Accepted, deletion.StatusCode);
            await app.StopAsync(Token);
        }

        var directory = Path.Combine(_host.Root, "server", "logs");
        var lines = Directory.GetFiles(directory, "*.log").SelectMany(File.ReadLines).ToArray();
        var actorAndTarget = $"actor={Owner} target={Member}";
        Assert.Contains(line => line.Contains("GET /quota/") && line.Contains($"{actorAndTarget} status=200"), lines);
        Assert.Contains(line => line.Contains("GET api/users/") && line.Contains($"{actorAndTarget} status=200"), lines);
        Assert.Contains(line => line.Contains("DELETE api/users/") && line.Contains($"{actorAndTarget} status=202"), lines);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Delete_CancelsOwnerOperationsOnTargetAndWaitsForExit(bool embedded)
    {
        await using var app = Prepare(embedded);
        var entered = Signal();
        var cancelled = Signal();
        var release = Signal();
        var active = 0;
        var aborted = 0;
        var reading = Signal();
        var revoked = Signal();
        app.MapGet("/member-read", async (CancellationToken token) =>
        {
            using var registration = token.Register(() => revoked.TrySetResult());
            reading.TrySetResult();
            await release.Task.WaitAsync(Timeout, Token);
        }).RequireAuthorization(WebAuthentication.Cookie);
        app.Use(async (http, next) =>
        {
            if (http.Request.Headers.ContainsKey("Hold-Request"))
            {
                // Hold the requests before model binding, as if their bodies were still arriving.
                using var registration = http.RequestAborted.Register(() =>
                {
                    if (Interlocked.Increment(ref aborted) == 3)
                        cancelled.TrySetResult();
                });
                if (Interlocked.Increment(ref active) == 3)
                    entered.TrySetResult();
                await release.Task.WaitAsync(Timeout, Token);
            }
            await next(http);
        });

        await app.StartAsync(Token);
        using var owner = await Login(app);
        using var db = _host.OpenDatabase();
        using var member = await Login(app, Member);
        var memberRead = member.GetAsync("/member-read", Token);
        owner.DefaultRequestHeaders.Add("Hold-Request", "1");
        var read = owner.GetAsync(Target, Token);
        owner.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{Version(app)}\"");
        var write = owner.PutAsJsonAsync(Target + "/limits", new UserQuotaOverrides(2048, 10), Token);
        owner.DefaultRequestHeaders.IfMatch.Clear();
        var scan = owner.PostAsJsonAsync(Target + "/recalculate", new { }, Token);
        owner.DefaultRequestHeaders.Remove("Hold-Request");
        try
        {
            await Task.WhenAll(entered.Task, reading.Task).WaitAsync(Timeout, Token);
            using var change = await member.PutAsJsonAsync("/api/credentials/password",
                new { currentPassword = "secret", newPassword = "updated" }, Token);
            Assert.AreEqual(HttpStatusCode.NoContent, change.StatusCode);
            await revoked.Task.WaitAsync(Timeout, Token);

            // Owner operations follow the target across credential changes and disable.
            var disabled = Change(app, Version(app), UserState.Disabled);
            Assert.AreEqual(0, Volatile.Read(ref aborted));
            Change(app, disabled, UserState.Deleting);
            await cancelled.Task.WaitAsync(Timeout, Token);
            Assert.IsTrue(db.Users.Any(u => u.UserId == Member));
            Assert.AreEqual(HttpStatusCode.Conflict, (await owner.GetAsync(Target, Token)).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await owner.GetAsync("/api/storage", Token)).StatusCode);
        }
        finally
        {
            release.TrySetResult();
        }

        Task requests = Task.WhenAll(memberRead, read, write, scan);
        await requests.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Until(() => !db.Users.Any(u => u.UserId == Member));
        db.ChangeTracker.Clear();
        AuthenticationTestHost.Credentials(app).AddAccount(AddMember(db, Member));
        var replacement = await owner.GetFromJsonAsync<JsonElement>(Target, Token);
        var overrides = replacement.GetProperty("overrides");
        Assert.AreEqual(JsonValueKind.Null, overrides.GetProperty("storageBytes").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, overrides.GetProperty("historyCount").ValueKind);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QuotaWrite_RejectsOldFormAfterAccountIdIsReused(bool embedded)
    {
        await using var app = Prepare(embedded);
        await app.StartAsync(Token);
        using var owner = await Login(app);
        var original = Version(app);
        var disabled = Change(app, original, UserState.Disabled);
        var pending = Change(app, disabled, UserState.Deleting);
        await app.Services.GetRequiredService<UserDeletionService>().ScheduleAsync(Member, pending).WaitAsync(Timeout, Token);
        using var db = _host.OpenDatabase();
        AuthenticationTestHost.Credentials(app).AddAccount(AddMember(db, Member));

        var limits = new UserQuotaOverrides(2048, 10);
        owner.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{original}\"");
        using var stale = await owner.PutAsJsonAsync(Target + "/limits", limits, Token);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var quota = db.UserStorageQuotas.AsNoTracking().Single(q => q.UserId == Member);
        Assert.IsNull(quota.MaxStorageBytes);
        Assert.IsNull(quota.MaxHistoryCount);

        owner.DefaultRequestHeaders.IfMatch.Clear();
        owner.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{Version(app)}\"");
        using var save = await owner.PutAsJsonAsync(Target + "/limits", limits, Token);
        Assert.AreEqual(HttpStatusCode.OK, save.StatusCode);
        using var later = await owner.PutAsJsonAsync(Target + "/limits", limits with { HistoryCount = 20 }, Token);
        Assert.AreEqual(HttpStatusCode.OK, later.StatusCode);
        Assert.AreEqual(20, db.UserStorageQuotas.AsNoTracking().Single(q => q.UserId == Member).MaxHistoryCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DelayedDeletion_DoesNotWaitForReplacementAccountConnections(bool embedded)
    {
        await using var app = Prepare(embedded);
        await app.StartAsync(Token);
        using var owner = await Login(app);
        using var db = _host.OpenDatabase();
        var service = app.Services.GetRequiredService<UserDeletionService>();
        var disabled = Change(app, Version(app), UserState.Disabled);
        var pending = Change(app, disabled, UserState.Deleting);
        await service.ScheduleAsync(Member, pending).WaitAsync(Timeout, Token);

        db.ChangeTracker.Clear();
        AuthenticationTestHost.Credentials(app).AddAccount(AddMember(db, Member));
        using var member = await Login(app, Member);
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(member.BaseAddress!, SignalRConstants.HubPath),
            options => options.Headers["Authorization"] = "Basic " + Convert.ToBase64String("member:secret"u8)).Build();
        await hub.StartAsync(Token);

        // Resume an old request that had already committed but had not yet scheduled cleanup.
        await service.ScheduleAsync(Member, pending).WaitAsync(Timeout, Token);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
        Assert.AreEqual(HttpStatusCode.OK, (await member.GetAsync("/api/session", Token)).StatusCode);
    }

    private sealed class SlowUpload(Task release) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[4096]);
            await stream.FlushAsync();
            await release.WaitAsync(Timeout);
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Delete_DrainsTransfersAndLateWritesBeforeReusingId(bool embedded)
    {
        await using var app = Prepare(embedded);
        var downloading = Signal();
        var uploadCancelled = Signal();
        var downloadCancelled = Signal();
        var release = Signal();
        var written = Signal();
        var reading = Signal();
        var stopped = Signal();
        app.Use(async (http, next) =>
        {
            if (http.Request.Path == "/file/slow")
            {
                using var registration = http.RequestAborted.Register(() => uploadCancelled.TrySetResult());
                try
                {
                    await next(http);
                }
                finally
                {
                    // Simulate an already dispatched write that finishes despite cancellation.
                    await release.Task.WaitAsync(Timeout, Token);
                    var writer = http.RequestServices.GetRequiredService<HistoryService>();
                    await writer.AddProfile(Member, new TextProfile(new string('z', 15000)), CancellationToken.None);
                    written.TrySetResult();
                }
                return;
            }

            if (http.Request.Path.StartsWithSegments("/api/history"))
            {
                using var registration = http.RequestAborted.Register(() => downloadCancelled.TrySetResult());
                http.Response.OnStarting(() =>
                {
                    downloading.TrySetResult();
                    return release.Task.WaitAsync(Timeout, Token);
                });
                await next(http);
                return;
            }
            await next(http);
        });
        app.MapGet("/reading", async (CancellationToken token) =>
        {
            reading.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            stopped.TrySetResult();
        }).RequireAuthorization(WebAuthentication.Cookie);
        await app.StartAsync(Token);
        using var owner = await Login(app);
        using var member = await Login(app, Member);
        member.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("member:secret"u8));
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var clipboard = app.Services.GetRequiredService<CurrentClipboardStore>();
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        var directory = env.GetUserDir(Member);
        using var db = _host.OpenDatabase();
        var original = Version(app);
        var limiter = app.Services.GetRequiredService<AuthenticationFailureLimiter>();
        var text = new string('x', 12000);
        foreach (var id in new[] { Owner, Member })
        {
            await history.AddProfile(id, new TextProfile(text), Token);
            await clipboard.SaveAsync(id, new ProfileDto { Text = id }, Token);
        }
        var hash = await new TextProfile(text).GetHash(Token);
        db.HistoryRecords.AddRange(new() { UserId = Member, Title = "protected", Pinned = true, Stared = true, Tags = ["label"] },
            new() { UserId = Member, IsDeleted = true });
        await db.SaveChangesAsync(Token);
        Assert.IsTrue(await quota.SaveOverridesAsync(Member, new(100000, 50), Token));
        (await member.PutAsync("/file/completed", new ByteArrayContent([1]), Token)).EnsureSuccessStatusCode();

        var read = owner.GetAsync("/reading", Token);
        var download = member.GetAsync($"/api/history/Text-{hash}/data", Token);
        var upload = member.PutAsync("/file/slow", new SlowUpload(release.Task), Token);
        try
        {
            await Task.WhenAll(reading.Task, downloading.Task).WaitAsync(Timeout, Token);
            await Until(() => Directory.EnumerateFiles(directory, "slow", SearchOption.AllDirectories).Any());
            var disabled = Change(app, original, UserState.Disabled);
            await Task.WhenAll(uploadCancelled.Task, downloadCancelled.Task).WaitAsync(Timeout, Token);
            for (var i = 0; i < 100; i++)
                limiter.Verify(null, Member, () => false);
            Assert.IsGreaterThan(TimeSpan.Zero, limiter.GetRetryAfter(null, Member));
            var pending = Change(app, disabled, UserState.Deleting);
            Assert.AreEqual(pending, Change(app, pending, UserState.Deleting));
            Assert.AreEqual(409, Assert.Throws<UserManagementException>(() => Change(app, pending, UserState.Enabled)).Status);
            using var save = await owner.PutAsJsonAsync(Target + "/limits", new UserQuotaOverrides(0, 0), Token);
            Assert.AreEqual(HttpStatusCode.Conflict, save.StatusCode);
            Assert.AreEqual(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(Target + "/recalculate", new { }, Token)).StatusCode);
            Assert.AreEqual(UserState.Deleting, db.Users.AsNoTracking().Single(u => u.UserId == Member).State);
            Assert.AreEqual(24000L, await quota.GetInstanceUsedBytesAsync(Token));
            Assert.IsTrue(Directory.Exists(directory));
        }
        finally
        {
            release.TrySetResult();
        }

        await written.Task.WaitAsync(Timeout, Token);
        await ((Task)Task.WhenAll(upload, download)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Until(() => !db.Users.Any(u => u.UserId == Member));
        Assert.IsFalse(Directory.Exists(directory));
        Assert.IsFalse(db.HistoryRecords.Any(r => r.UserId == Member));
        Assert.IsFalse(db.UserHistorySettings.Any(r => r.UserId == Member));
        Assert.IsFalse(db.UserStorageQuotas.Any(r => r.UserId == Member));
        Assert.AreEqual(12000L, await quota.GetInstanceUsedBytesAsync(Token));
        Assert.AreEqual(Owner, (await clipboard.ReadAsync(Owner, Token)).Text);
        Assert.AreEqual(Owner, db.HistoryRecords.Single().UserId);
        Assert.IsFalse(stopped.Task.IsCompleted);

        Assert.AreEqual(TimeSpan.Zero, limiter.GetRetryAfter(null, Member));
        db.ChangeTracker.Clear();
        AuthenticationTestHost.Credentials(app).AddAccount(AddMember(db, Member));
        Assert.AreEqual(string.Empty, (await member.GetFromJsonAsync<ProfileDto>("/SyncClipboard.json", Token))?.Text);
        Assert.AreEqual(HttpStatusCode.NotFound, (await member.GetAsync($"/api/history/Text-{hash}/data", Token)).StatusCode);
        Assert.AreEqual(new UserQuotaOverrides(null, null), (await quota.GetUserAsync(Member, Token))?.Overrides);
        Assert.AreEqual(0L, await quota.GetUserUsedBytesAsync(Member, Token));
        await app.StopAsync(Token);
        await stopped.Task.WaitAsync(Timeout, Token);
        await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisabledAccount_StillCleansHistory_DeletionCancelsRetention(bool embedded)
    {
        await using var app = Prepare(embedded);
        await app.StartAsync(Token);
        using var owner = await Login(app);
        using var db = _host.OpenDatabase();
        var disabled = Change(app, Version(app), UserState.Disabled);
        db.UserHistorySettings.Single(s => s.UserId == Member).HistoryRetentionMinutes = 1;
        var old = DateTime.UtcNow.AddDays(-1);
        db.HistoryRecords.AddRange(new() { UserId = Member, LastModified = old, LastAccessed = old },
            new() { UserId = Member, LastModified = old, LastAccessed = old, Stared = true });
        await db.SaveChangesAsync(Token);

        var cleaner = app.Services.GetServices<IHostedService>().OfType<HistoryCleaner>().Single();
        var cleanup = cleaner.ApplyRetentionPoliciesAsync(Token);
        await Until(() => db.HistoryRecords.Any(r => r.UserId == Member && r.IsDeleted && !r.Stared));
        Assert.IsFalse(db.HistoryRecords.AsNoTracking().Single(r => r.Stared).IsDeleted);
        Change(app, disabled, UserState.Deleting);
        // Cancellation must interrupt the ten-second delay between retention batches.
        await cleanup.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await Until(() => !db.Users.Any(u => u.UserId == Member));
        Assert.IsFalse(db.HistoryRecords.Any(r => r.UserId == Member));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restart_ContinuesOtherDeletionsEvenWhenFailureMarkerCannotBeSaved(bool embedded)
    {
        await using (var app = Prepare(embedded))
        {
            using var seed = _host.OpenDatabase();
            seed.Users.Single(u => u.UserId == Member).State = UserState.Deleting;
            AddMember(seed, "blocked", UserState.Deleting);
            AddMember(seed, "healthy", UserState.Deleting);
            seed.HistoryRecords.AddRange(new() { UserId = Member, Stared = true },
                new() { UserId = "blocked", IsDeleted = true }, new() { UserId = "healthy", Pinned = true });
            await seed.SaveChangesAsync(Token);
            seed.UserStorageQuotas.Where(q => q.UserId == "blocked").ExecuteDelete();
            seed.Database.ExecuteSqlRaw("""
                CREATE TRIGGER fail_usage BEFORE INSERT ON UserStorageQuotas WHEN NEW.UserId = 'blocked'
                BEGIN SELECT RAISE(ABORT, 'blocked'); END;
                CREATE TRIGGER fail_delete BEFORE DELETE ON Users WHEN OLD.UserId IN ('member', 'blocked')
                BEGIN SELECT RAISE(ABORT, 'blocked'); END;
                CREATE TRIGGER fail_mark BEFORE UPDATE OF State ON Users WHEN OLD.UserId = 'blocked'
                BEGIN SELECT RAISE(ABORT, 'blocked'); END;
                """);
            var clipboard = app.Services.GetRequiredService<CurrentClipboardStore>();
            foreach (var id in new[] { Member, "blocked", "healthy" })
                await clipboard.SaveAsync(id, new ProfileDto { Text = "old" }, Token);
        }

        using var db = _host.OpenDatabase();
        await using (var app = Configure(embedded))
        {
            await app.StartAsync(Token);
            var env = app.Services.GetRequiredService<ServerEnvProvider>();
            await Until(() => db.Users.Any(u => u.UserId == Member && u.State == UserState.DeletionFailed)
                && !db.Users.Any(u => u.UserId == "healthy") && !Directory.Exists(env.GetUserDir("blocked")));
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
            using var login = await client.PostAsJsonAsync("/api/session", new { userName = "owner", password = "secret" }, Token);
            login.EnsureSuccessStatusCode();
            await app.StopAsync(Token);
            var failed = db.Users.AsNoTracking().Single(u => u.UserId == "blocked");
            Assert.AreEqual(UserState.Deleting, failed.State);
            Assert.AreEqual(2, db.HistoryRecords.Count());
            Assert.AreEqual(3, db.UserHistorySettings.Count());
            Assert.AreEqual(2, db.UserStorageQuotas.Count());
            db.Database.ExecuteSqlRaw("DROP TRIGGER fail_delete; DROP TRIGGER fail_mark; DROP TRIGGER fail_usage;");
        }

        await using var restarted = Configure(embedded);
        await restarted.StartAsync(Token);
        await Until(() => db.Users.Count() == 1);
        Assert.AreEqual(Owner, db.Users.Single().UserId);
        Assert.AreEqual(Owner, db.UserHistorySettings.Single().UserId);
        Assert.AreEqual(Owner, db.UserStorageQuotas.Single().UserId);
        Assert.IsFalse(db.HistoryRecords.Any());

        var directory = restarted.Services.GetRequiredService<ServerEnvProvider>().GetUserDir(Member);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "SyncClipboard.json"), """{"Text":"manual restore"}""", Token);
        AuthenticationTestHost.Credentials(restarted).AddAccount(AddMember(db, Member));
        using var member = new HttpClient { BaseAddress = new Uri(restarted.Urls.Single()) };
        member.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("member:secret"u8));
        Assert.AreEqual("manual restore", (await member.GetFromJsonAsync<ProfileDto>("/SyncClipboard.json", Token))?.Text);
    }
}
