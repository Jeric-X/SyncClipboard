using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncClipboard.Test.Server.History;

[TestClass]
public class HistorySettingsApiTests
{
    private const string Route = "/api/account/history-settings";
    private const string Header = "X-SyncClipboard-Request";
    private readonly AuthenticationTestHost _host = new();
    private sealed record Settings(uint MaxSavedHistoryCount, uint HistoryRetentionMinutes,
        bool ProtectTaggedRecords, bool ProtectTitledRecords);
    private static readonly Settings Defaults = new(1000, 0, true, true);
    private static readonly Settings Custom = new(0, 75, false, true);
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private static HttpClient Browser(WebApplication app)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        client.DefaultRequestHeaders.Add(Header, "1");
        return client;
    }

    private async Task Login(HttpClient client, string password, string userName = "user")
    {
        using var response = await client.PostAsJsonAsync("/api/session", new { userName, password }, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task ChangePassword(HttpClient client, string currentPassword, string newPassword)
    {
        using var response = await client.PutAsJsonAsync("/api/account/password", new { currentPassword, newPassword }, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task CompleteInitialChange(HttpClient client)
    {
        await Login(client, "initial");
        var setup = new { userName = "updated", newPassword = "changed" };
        Assert.AreEqual(HttpStatusCode.NoContent, await Put(client, setup, "/api/account/initial-credentials"));
        await Login(client, "changed", "updated");
    }

    private async Task CheckSettings(HttpClient client, Settings expected, string route = Route)
    {
        using var response = await client.GetAsync(route, Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(Token);
        Assert.IsTrue(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected, JsonSerializerOptions.Web), json));
    }

    private async Task<HttpStatusCode> Put(HttpClient client, object settings, string route = Route)
    {
        using var response = await client.PutAsJsonAsync(route, settings, Token);
        Assert.IsEmpty(response.Headers.WwwAuthenticate);
        return response.StatusCode;
    }

    private async Task CheckDenied(HttpClient client, HttpStatusCode status)
    {
        using var response = await client.GetAsync(Route, Token);
        Assert.AreEqual(status, response.StatusCode);
        Assert.IsEmpty(response.Headers.WwwAuthenticate);
        Assert.AreEqual(status, await Put(client, Custom));
    }

    [TestMethod]
    public async Task Access_RequiresCookieAndCompletedPasswordChangeAndProtectsWrites()
    {
        await using var app = _host.Configure("user", "initial");
        await app.StartAsync(Token);
        using var client = Browser(app);
        await CheckDenied(client, HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("user:initial"u8));
        await CheckDenied(client, HttpStatusCode.Unauthorized);
        await Login(client, "initial");
        await CheckDenied(client, HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Authorization = null;
        var setup = new { userName = "updated", newPassword = "changed" };
        Assert.AreEqual(HttpStatusCode.NoContent, await Put(client, setup, "/api/account/initial-credentials"));
        await CheckDenied(client, HttpStatusCode.Unauthorized);
        await Login(client, "changed", "updated");
        client.DefaultRequestHeaders.Remove(Header);
        Assert.AreEqual(HttpStatusCode.Forbidden, await Put(client, Custom));
        client.DefaultRequestHeaders.Add(Header, "0");
        Assert.AreEqual(HttpStatusCode.Forbidden, await Put(client, Custom));
        await CheckSettings(client, Defaults);
    }

    [TestMethod]
    public async Task InvalidOrIncompleteReplacement_LeavesAllValuesUnchanged()
    {
        await using var app = _host.Configure("user", "initial");
        await app.StartAsync(Token);
        using var client = Browser(app);
        await CompleteInitialChange(client);

        var valid = JsonSerializer.SerializeToNode(Custom, JsonSerializerOptions.Web)!.AsObject();
        foreach (var key in valid.Select(pair => pair.Key))
        {
            var partial = valid.DeepClone().AsObject();
            partial.Remove(key);
            Assert.AreEqual(HttpStatusCode.BadRequest, await Put(client, partial), key);
        }

        foreach (var key in new[] { "maxSavedHistoryCount", "historyRetentionMinutes" })
        {
            foreach (var invalid in new JsonNode?[] { -1, 4294967296L, 0.5, "1", null })
            {
                var input = valid.DeepClone();
                input[key] = invalid;
                Assert.AreEqual(HttpStatusCode.BadRequest, await Put(client, input), key);
            }
        }
        await CheckSettings(client, Defaults);
    }

    [TestMethod]
    public async Task Save_OnlyUpdatesCurrentUserAndSurvivesCredentialChangesAndRestart()
    {
        var replacement = new Settings(uint.MaxValue, uint.MaxValue, true, false);
        await using (var app = _host.Configure("user", "initial"))
        {
            await app.StartAsync(Token);
            using var client = Browser(app);
            await CompleteInitialChange(client);
            using var db = _host.OpenDatabase();
            db.Users.Add(new()
            {
                UserId = "other",
                UserName = "someone",
                PasswordHash = _host.Owner().PasswordHash,
                PasswordChangeRequired = false
            });
            db.UserHistorySettings.Add(new() { UserId = "other", MaxSavedHistoryCount = 7 });
            db.SaveChanges();

            var forged = JsonSerializer.SerializeToNode(Custom, JsonSerializerOptions.Web)!;
            forged["userId"] = "other";
            Assert.AreEqual(HttpStatusCode.BadRequest, await Put(client, forged));
            const string query = Route + "?userId=other";
            await CheckSettings(client, Defaults, query);
            Assert.AreEqual(HttpStatusCode.NoContent, await Put(client, Custom, query));
            await CheckSettings(client, Custom);

            using var rename = await client.PutAsJsonAsync("/api/account/username", new { userName = "new" }, Token);
            Assert.AreEqual(HttpStatusCode.NoContent, rename.StatusCode);
            await Login(client, "changed", "new");
            await CheckSettings(client, Custom);
            Assert.AreEqual(HttpStatusCode.NoContent, await Put(client, replacement));
            await ChangePassword(client, "changed", "final");
        }

        await using var restarted = _host.Configure("user", "initial");
        await restarted.StartAsync(Token);
        using var browser = Browser(restarted);
        await Login(browser, "final", "new");
        await CheckSettings(browser, replacement);
        using var database = _host.OpenDatabase();
        var other = database.UserHistorySettings.Single(row => row.UserId == "other");
        Assert.AreEqual(new Settings(7, 0, true, true), new Settings(other.MaxSavedHistoryCount,
            other.HistoryRetentionMinutes, other.ProtectTaggedRecords, other.ProtectTitledRecords));
    }

    [TestMethod]
    public async Task FailedSave_PreservesPolicyAndAllowsRetryWithoutDisconnectingClients()
    {
        await using var app = _host.Configure("user", "initial");
        await app.StartAsync(Token);
        using var client = Browser(app);
        using var other = Browser(app);
        await CompleteInitialChange(client);
        await Login(other, "changed", "updated");
        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = "Basic " + Convert.ToBase64String("updated:changed"u8)).Build();
        await hub.StartAsync(Token);

        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_save BEFORE UPDATE ON UserHistorySettings
            BEGIN SELECT RAISE(ABORT, 'blocked'); END
            """);
        Assert.AreEqual(HttpStatusCode.InternalServerError, await Put(client, Custom));
        await CheckSettings(other, Defaults);
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_save");
        Assert.AreEqual(HttpStatusCode.NoContent, await Put(client, Custom));
        await CheckSettings(other, Custom);
        await CheckSettings(client, Custom);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
    }
}
