using Moq;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SyncClipboard.Test.Client.RemoteServer;

[TestClass]
public class OfficialAdapterAuthenticationTests
{
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    public async Task ReapplyConfig_ClosingThePreviousHubDoesNotReportAConnectionFailure()
    {
        const string userName = "user";
        const string password = "test-password";
        using var host = new AuthenticationTestHost();
        File.WriteAllText(host.LegacyPath, JsonSerializer.Serialize(new { AppSettings = new { userName, password } }));
        await using var app = host.Configure();
        await app.StartAsync(Token);
        var appConfig = Mock.Of<IAppConfig>(config => config.AppStringId == "SyncClipboard" && config.AppVersion == "1.0");
        using var adapter = new OfficialAdapter(Mock.Of<ILogger>(), appConfig);
        var url = app.Urls.Single();
        await ConnectAsync(adapter, url, userName, password);

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.ServerDisconnected += _ => disconnected.TrySetResult();
        await ConnectAsync(adapter, url, userName, password);
        Assert.IsFalse(disconnected.Task.IsCompleted);
    }

    [TestMethod]
    [DataRow("user")]
    [DataRow("用户😀")]
    public async Task PasswordChange_RevokesConnectionAndAllowsReconnectAfterRestart(string userName)
    {
        const string password = "old:password";
        var newName = userName + "-updated";
        const string newPassword = "新:密码";
        using var host = new AuthenticationTestHost();
        File.WriteAllText(host.LegacyPath, JsonSerializer.Serialize(new { AppSettings = new { userName, password } }));
        var appConfig = Mock.Of<IAppConfig>(config => config.AppStringId == "SyncClipboard" && config.AppVersion == "1.0");
        using var adapter = new OfficialAdapter(Mock.Of<ILogger>(), appConfig);
        await using (var app = host.Configure())
        {
            await app.StartAsync(Token);
            var url = app.Urls.Single();
            await ConnectAsync(adapter, url, userName, password);

            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.ServerDisconnected += _ => disconnected.TrySetResult();
            using var browser = new HttpClient { BaseAddress = new Uri(url) };
            browser.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
            using var login = await browser.PostAsJsonAsync("/api/session", new { userName, password }, Token);
            Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
            var change = new { userName = newName, newPassword };
            using var response = await browser.PutAsJsonAsync("/api/account/initial-credentials", change, Token);
            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);

            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var denied = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => adapter.GetServerTimeAsync(Token));
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            await ConnectAsync(adapter, url, newName, newPassword);
            adapter.StopListening();
        }

        await using var restarted = host.Configure();
        await restarted.StartAsync(Token);
        await ConnectAsync(adapter, restarted.Urls.Single(), newName, newPassword);
    }

    private async Task ConnectAsync(OfficialAdapter adapter, string url, string userName, string password)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnConnected() => connected.TrySetResult();
        void OnDisconnected(Exception? error) => connected.TrySetException(error ?? new IOException("SignalR disconnected."));

        adapter.ServerConnected += OnConnected;
        adapter.ServerDisconnected += OnDisconnected;
        try
        {
            adapter.SetConfig(new OfficialConfig { RemoteURL = url, UserName = userName, Password = password }, new());
            adapter.ApplyConfig();
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await adapter.GetServerTimeAsync(Token);
            await adapter.TestConnectionAsync(Token);
        }
        finally
        {
            adapter.ServerConnected -= OnConnected;
            adapter.ServerDisconnected -= OnDisconnected;
        }
    }
}
