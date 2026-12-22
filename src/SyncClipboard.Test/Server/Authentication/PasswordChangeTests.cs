using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class PasswordChangeTests
{
    private const string Original = "old:password";
    private const string Replacement = "新:password";
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private async Task<WebApplication> StartAsync()
    {
        File.WriteAllText(_host.LegacyPath, """{"AppSettings":{"UserName":"user","Password":"old:password"}}""");
        var app = _host.Configure();
        await app.StartAsync(Token);
        return app;
    }

    private static AuthenticationHeaderValue Basic(string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"user:{password}")));

    private static HttpClient BasicClient(WebApplication app, string password)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = Basic(password);
        return client;
    }

    private static HttpClient Browser(WebApplication app)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        return client;
    }

    private async Task LoginAsync(HttpClient browser)
    {
        var login = new { userName = "user", password = Original };
        using var response = await browser.PostAsJsonAsync("/api/session", login, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static HubConnection Hub(WebApplication app, string password) =>
        new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = Basic(password).ToString()).Build();

    private async Task<HttpStatusCode> ChangeAsync(HttpClient client, string currentPassword, string newPassword)
    {
        using var response = await client.PutAsJsonAsync("/api/account/password", new { currentPassword, newPassword }, Token);
        return response.StatusCode;
    }

    [TestMethod]
    public async Task Change_RevokesOldConnectionsAndPersistsNewPassword()
    {
        await using var app = await StartAsync();
        var checker = AuthenticationTestHost.Credentials(app);
        using var oldClient = BasicClient(app, Original);
        await using var hub = Hub(app, Original);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await hub.StartAsync(Token);

        using var browser = Browser(app);
        await LoginAsync(browser);
        Assert.AreEqual(HttpStatusCode.NoContent, await ChangeAsync(browser, Original, Replacement));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var denied = await oldClient.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        await using var replacement = Hub(app, Replacement);
        await replacement.StartAsync(Token);
        Assert.AreEqual(HubConnectionState.Connected, replacement.State);
        Assert.IsFalse(checker.PasswordChangeRequired);
        Assert.AreNotEqual(Replacement, _host.Owner().PasswordHash);

        var restarted = _host.Open("user", Original);
        Assert.IsFalse(restarted.PasswordChangeRequired);
        Assert.IsTrue(restarted.Check("user", Replacement));
        Assert.IsFalse(restarted.Check("user", Original));
    }

    [TestMethod]
    public async Task InvalidRequests_LeaveOriginalCredentialsIntact()
    {
        await using var app = await StartAsync();
        var checker = AuthenticationTestHost.Credentials(app);
        var saved = _host.Owner().PasswordHash;
        using var client = Browser(app);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await ChangeAsync(client, Original, Replacement));
        await LoginAsync(client);
        Assert.AreEqual(HttpStatusCode.BadRequest, await ChangeAsync(client, "wrong", Replacement));
        Assert.AreEqual(HttpStatusCode.BadRequest, await ChangeAsync(client, Original, Original));
        Assert.AreEqual(HttpStatusCode.BadRequest, await ChangeAsync(client, Original, " "));
        Assert.IsTrue(checker.Check("user", Original));
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.AreEqual(saved, _host.Owner().PasswordHash);
    }

    [TestMethod]
    public async Task WriteFailure_LeavesPasswordAndConnectionUsableAndAllowsRetry()
    {
        await using var app = await StartAsync();
        var checker = AuthenticationTestHost.Credentials(app);
        var saved = _host.Owner().PasswordHash;
        using var client = Browser(app);
        await LoginAsync(client);
        await using var hub = Hub(app, Original);
        await hub.StartAsync(Token);

        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_change BEFORE UPDATE ON Users
            BEGIN SELECT RAISE(ABORT, 'blocked'); END
            """);
        Assert.AreEqual(HttpStatusCode.InternalServerError, await ChangeAsync(client, Original, Replacement));
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_change");

        Assert.IsTrue(_host.Owner().PasswordChangeRequired);
        Assert.AreEqual(saved, _host.Owner().PasswordHash);
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
        using var sync = BasicClient(app, Original);
        using var time = await sync.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.OK, time.StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, await ChangeAsync(client, Original, Replacement));
    }

    [TestMethod]
    public async Task ConcurrentChanges_OnlyOnePasswordWins()
    {
        await using var app = await StartAsync();
        var checker = AuthenticationTestHost.Credentials(app);
        using var client = Browser(app);
        await LoginAsync(client);
        string[] passwords = [Replacement, "other:password"];
        var results = await Task.WhenAll(passwords.Select(password => ChangeAsync(client, Original, password)));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.NoContent, HttpStatusCode.Unauthorized }, results);
        var restarted = _host.Open();
        var winner = passwords[Array.IndexOf(results, HttpStatusCode.NoContent)];
        Assert.IsTrue(checker.Check("user", winner));
        Assert.IsTrue(restarted.Check("user", winner));
    }

    [TestMethod]
    public async Task StaticCredentials_StillAllowHttpAndSignalR()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        var config = new ServerPara(0, _host.Root, "user", Original, false, "", "", true, path, false, 0, 0, services);
        await using var app = await Web.StartAsync(config);
        using var client = BasicClient(app, Original);
        using var response = await client.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var db = _host.OpenDatabase();
        Assert.IsEmpty(db.Users);
        await using var hub = Hub(app, Original);
        await hub.StartAsync(Token);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
    }
}
