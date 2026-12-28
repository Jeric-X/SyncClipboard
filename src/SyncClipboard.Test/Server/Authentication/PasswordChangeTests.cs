using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Constants;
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

    private static AuthenticationHeaderValue Basic(string password, string userName = "user") =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}")));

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

    private static HubConnection Hub(WebApplication app, string password, string userName = "user") =>
        new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = Basic(password, userName).ToString()).Build();

    private async Task<HttpStatusCode> SetupAsync(HttpClient client, string userName, string newPassword)
    {
        using var response = await client.PutAsJsonAsync("/api/account/initial-credentials", new { userName, newPassword }, Token);
        return response.StatusCode;
    }

    [TestMethod]
    public async Task Setup_RevokesOldConnectionsAndPersistsNewCredentials()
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
        Assert.AreEqual(HttpStatusCode.NoContent, await SetupAsync(browser, "updated", Replacement));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var denied = await oldClient.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        await using var replacement = Hub(app, Replacement, "updated");
        await replacement.StartAsync(Token);
        Assert.AreEqual(HubConnectionState.Connected, replacement.State);
        Assert.IsFalse(checker.PasswordChangeRequired);
        Assert.AreNotEqual(Replacement, _host.Owner().PasswordHash);

        var restarted = _host.Open("user", Original);
        Assert.IsFalse(restarted.PasswordChangeRequired);
        Assert.IsTrue(restarted.Check("updated", Replacement));
        Assert.IsFalse(restarted.Check("user", Original));
    }

    [TestMethod]
    public async Task InvalidRequests_LeaveOriginalCredentialsIntact()
    {
        await using var app = await StartAsync();
        var checker = AuthenticationTestHost.Credentials(app);
        var saved = _host.Owner().PasswordHash;
        using var client = Browser(app);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await SetupAsync(client, "updated", Replacement));
        await LoginAsync(client);
        Assert.AreEqual(HttpStatusCode.BadRequest, await SetupAsync(client, "updated", Original));
        Assert.AreEqual(HttpStatusCode.BadRequest, await SetupAsync(client, "updated", " "));
        Assert.AreEqual(HttpStatusCode.BadRequest, await SetupAsync(client, "bad:name", Replacement));
        Assert.AreEqual(HttpStatusCode.BadRequest, await SetupAsync(client, new string('a', 65), Replacement));
        Assert.AreEqual(HttpStatusCode.BadRequest, await SetupAsync(client, "updated", new string('p', 16 * 1024)));
        Assert.IsTrue(checker.Check("user", Original));
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.AreEqual("user", _host.Owner().UserName);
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
        Assert.AreEqual(HttpStatusCode.InternalServerError, await SetupAsync(client, "updated", Replacement));
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_change");

        Assert.IsTrue(_host.Owner().PasswordChangeRequired);
        Assert.AreEqual("user", _host.Owner().UserName);
        Assert.AreEqual(saved, _host.Owner().PasswordHash);
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
        using var sync = BasicClient(app, Original);
        using var time = await sync.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.OK, time.StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, await SetupAsync(client, "updated", Replacement));
    }

    [TestMethod]
    public async Task ConcurrentChanges_OnlyOnePasswordWins()
    {
        await using var app = await StartAsync();
        var checker = AuthenticationTestHost.Credentials(app);
        using var client = Browser(app);
        await LoginAsync(client);
        string[] passwords = [Replacement, "other:password"];
        var results = await Task.WhenAll(passwords.Select(password => SetupAsync(client, "updated", password)));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.NoContent, HttpStatusCode.Unauthorized }, results);
        var restarted = _host.Open();
        var winner = passwords[Array.IndexOf(results, HttpStatusCode.NoContent)];
        Assert.IsTrue(checker.Check("updated", winner));
        Assert.IsTrue(restarted.Check("updated", winner));
    }
}
