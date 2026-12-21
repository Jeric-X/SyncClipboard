using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Hubs;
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
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string SettingsPath => Path.Combine(_root.FullName, "server-settings.json");
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private async Task<WebApplication> StartAsync(ICredentialChecker checker)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(checker);
        builder.Services.AddAuthentication("Basic")
            .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>("Basic", null);
        builder.Services.AddAuthorization();
        builder.Services.AddSignalR();
        builder.Services.AddControllers().AddApplicationPart(typeof(PasswordController).Assembly);
        var app = builder.Build();
        app.MapGet("/probe", () => "OK").RequireAuthorization();
        app.MapHub<SyncClipboardHub>(SignalRConstants.HubPath);
        app.MapControllers();

        await app.StartAsync(Token);
        return app;
    }

    private static AuthenticationHeaderValue Basic(string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"user:{password}")));

    private static HttpClient Client(WebApplication app, string password)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = Basic(password);
        return client;
    }

    private static HubConnection Hub(WebApplication app, string password) =>
        new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = Basic(password).ToString()).Build();

    private async Task<HttpStatusCode> ChangeAsync(HttpClient client, string currentPassword, string newPassword)
    {
        using var response = await client.PostAsJsonAsync("/api/password", new { currentPassword, newPassword }, Token);
        return response.StatusCode;
    }

    [TestMethod]
    public async Task Change_RevokesOldConnectionsAndPersistsNewPassword()
    {
        var checker = FileCredentialChecker.Open(_root.FullName, "user", Original);
        await using var app = await StartAsync(checker);
        using var oldClient = Client(app, Original);
        await using var hub = Hub(app, Original);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await hub.StartAsync(Token);

        Assert.AreEqual(HttpStatusCode.NoContent, await ChangeAsync(oldClient, Original, Replacement));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var denied = await oldClient.GetAsync("/probe", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        await using var replacement = Hub(app, Replacement);
        await replacement.StartAsync(Token);
        Assert.AreEqual(HubConnectionState.Connected, replacement.State);
        Assert.IsFalse(checker.PasswordChangeRequired);
        Assert.DoesNotContain(Replacement, File.ReadAllText(SettingsPath));

        var restarted = FileCredentialChecker.Open(_root.FullName, "user", Original);
        Assert.IsFalse(restarted.PasswordChangeRequired);
        Assert.IsTrue(restarted.Check("user", Replacement));
        Assert.IsFalse(restarted.Check("user", Original));
    }

    [TestMethod]
    public async Task InvalidRequests_LeaveOriginalCredentialsIntact()
    {
        var checker = FileCredentialChecker.Open(_root.FullName, "user", Original);
        var saved = File.ReadAllText(SettingsPath);
        await using var app = await StartAsync(checker);
        using var client = Client(app, Original);
        using var unauthorized = Client(app, "wrong");
        Assert.AreEqual(HttpStatusCode.Unauthorized, await ChangeAsync(unauthorized, Original, Replacement));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await ChangeAsync(client, "wrong", Replacement));
        Assert.AreEqual(HttpStatusCode.BadRequest, await ChangeAsync(client, Original, Original));
        Assert.AreEqual(HttpStatusCode.BadRequest, await ChangeAsync(client, Original, " "));
        Assert.IsTrue(checker.Check("user", Original));
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.AreEqual(saved, File.ReadAllText(SettingsPath));
    }

    [TestMethod]
    public async Task WriteFailure_LeavesPasswordAndConnectionUsableAndAllowsRetry()
    {
        var checker = FileCredentialChecker.Open(_root.FullName, "user", Original);
        var saved = File.ReadAllText(SettingsPath);
        await using var app = await StartAsync(checker);
        using var client = Client(app, Original);
        await using var hub = Hub(app, Original);
        await hub.StartAsync(Token);

        var offline = _root.FullName + ".offline";
        Directory.Move(_root.FullName, offline);
        try
        {
            Assert.AreEqual(HttpStatusCode.InternalServerError, await ChangeAsync(client, Original, Replacement));
        }
        finally
        {
            Directory.Move(offline, _root.FullName);
        }

        Assert.AreEqual(saved, File.ReadAllText(SettingsPath));
        Assert.IsTrue(checker.PasswordChangeRequired);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
        Assert.AreEqual(HttpStatusCode.NoContent, await ChangeAsync(client, Original, Replacement));
    }

    [TestMethod]
    public async Task ConcurrentChanges_OnlyOnePasswordWins()
    {
        var checker = FileCredentialChecker.Open(_root.FullName, "user", Original);
        await using var app = await StartAsync(checker);
        using var client = Client(app, Original);
        string[] passwords = [Replacement, "other:password"];
        var results = await Task.WhenAll(passwords.Select(password => ChangeAsync(client, Original, password)));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.NoContent, HttpStatusCode.Unauthorized }, results);
        var restarted = FileCredentialChecker.Open(_root.FullName, null, null);
        var winner = passwords[Array.IndexOf(results, HttpStatusCode.NoContent)];
        Assert.IsTrue(checker.Check("user", winner));
        Assert.IsTrue(restarted.Check("user", winner));
    }

    [TestMethod]
    public async Task StaticCredentials_StillAllowHttpAndSignalR()
    {
        await using var app = await StartAsync(new StaticCredentialChecker("user", Original));
        using var client = Client(app, Original);
        using var response = await client.GetAsync("/probe", Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        await using var hub = Hub(app, Original);
        await hub.StartAsync(Token);
        Assert.AreEqual(HubConnectionState.Connected, hub.State);
    }
}
