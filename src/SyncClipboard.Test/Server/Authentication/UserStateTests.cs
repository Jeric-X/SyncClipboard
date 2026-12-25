using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class UserStateTests
{
    private const string Member = "member";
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

    private static void AddMember(ServerDbContext db)
    {
        var user = new UserEntity
        {
            UserId = Member,
            UserName = Member,
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword(Member, "secret"),
            PasswordChangeRequired = false
        };
        db.Users.Add(user);
        db.UserHistorySettings.Add(new() { UserId = Member });
        db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
        db.SaveChanges();
    }

    private WebApplication Prepare(bool embedded)
    {
        using (var setup = (IDisposable)Configure(embedded))
        using (var db = _host.OpenDatabase())
        {
            Assert.IsFalse(db.Database.HasPendingModelChanges());
            db.Users.Single().PasswordChangeRequired = false;
            AddMember(db);
        }

        return LoadAccounts(embedded);
    }

    private WebApplication LoadAccounts(bool embedded)
    {
        var app = Configure(embedded);
        using var accounts = _host.OpenDatabase();
        AuthenticationTestHost.Credentials(app).AddAccount(accounts.Users.Single(u => u.UserId == Member));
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
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/account", Token)).StatusCode);
        Assert.AreEqual(412, Assert.Throws<UserManagementException>(() => Change(app, original, UserState.Enabled)).Status);
        Assert.IsNull(AuthenticationTestHost.Credentials(app).Authenticate(null, Member, "secret").Account);

        Change(app, disabled, UserState.Enabled);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/account", Token)).StatusCode);
        using var fresh = await Login(app, Member);
        Assert.AreEqual(HttpStatusCode.OK, (await fresh.GetAsync("/api/account", Token)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await owner.GetAsync("/api/account", Token)).StatusCode);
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
                if (http.Request.Path == "/api/account/password")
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
            var request = member.PutAsJsonAsync("/api/account/password",
                new { currentPassword = "secret", newPassword = "new" }, Token);
            await editing.Task.WaitAsync(Timeout, Token);
            beforeRestart = Change(app, original, UserState.Disabled);
            await aborted.Task.WaitAsync(Timeout, Token);
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await using var restarted = LoadAccounts(embedded);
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
        Assert.AreEqual(HttpStatusCode.OK, (await fresh.GetAsync("/api/account", Token)).StatusCode);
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
            if (context.Request.Path == "/api/account/password")
            {
                authenticated.TrySetResult();
                await resume.Task.WaitAsync(Timeout, Token);
            }
        };

        await app.StartAsync(Token);
        using var member = await Login(app, Member);
        using var other = await Login(app, Member);
        var password = member.PutAsJsonAsync("/api/account/password",
            new { currentPassword = "secret", newPassword = "changed" }, Token);
        await authenticated.Task.WaitAsync(Timeout, Token);
        using var rename = await other.PutAsJsonAsync("/api/account/username", new { userName = "renamed" }, Token);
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
        using var changed = await member.PutAsJsonAsync("/api/account/password",
            new { currentPassword = "secret", newPassword = "changed" }, Token);
        changed.EnsureSuccessStatusCode();
        Assert.AreEqual(412, Assert.Throws<UserManagementException>(() => Change(app, original, UserState.Disabled)).Status);

        using var fresh = await Login(app, Member, "changed");
        using var logout = await owner.DeleteAsync("/api/session", Token);
        logout.EnsureSuccessStatusCode();
        var latest = Version(app);
        Assert.AreEqual(401, Assert.Throws<UserManagementException>(() => Change(app, latest, UserState.Disabled)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await fresh.GetAsync("/api/account", Token)).StatusCode);
    }
}
