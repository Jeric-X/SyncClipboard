using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using EmbeddedService = SyncClipboard.Core.UserServices.ServerService.ServerService;

namespace SyncClipboard.Test.Client.ServerService;

[TestClass]
public class EmbeddedServerTests
{
    private readonly AuthenticationTestHost _host = new();
    private readonly ConfigurationTestServices _configuration = new();
    private readonly ServiceProvider _services;
    private readonly ConfigManager _config;
    private readonly EmbeddedService _server;
    private readonly ServerConfigViewModel _page;
    private readonly Mock<IMainWindowDialog> _dialog = new(MockBehavior.Strict);
    private Task _transition = Task.CompletedTask;

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    public EmbeddedServerTests()
    {
        var dispatcher = new Mock<IThreadDispatcher>();
        dispatcher.Setup(d => d.RunOnMainThreadAsync(It.IsAny<Action>())).Returns((Action action) =>
        {
            action();
            return Task.CompletedTask;
        });
        dispatcher.Setup(d => d.RunOnMainThreadAsync(It.IsAny<Func<Task>>()))
            .Returns((Func<Task> action) => _transition = action());
        _config = new ConfigManager(Path.Combine(_host.Root, "desktop.json"), _configuration.Upgrader);
        _services = new ServiceCollection().AddSingleton(_config).AddSingleton(dispatcher.Object)
            .AddSingleton(Mock.Of<ITrayIcon>()).AddSingleton(Mock.Of<IContextMenu>()).AddSingleton(Mock.Of<ILogger>())
            .BuildServiceProvider();
        var site = Directory.CreateDirectory(Path.Combine(_host.Root, "site"));
        File.WriteAllText(Path.Combine(site.FullName, "index.html"), "embedded");
        _server = new EmbeddedService(_services, _host.Root, site.FullName);
        _dialog.Setup(d => d.ShowConfirmationAsync(Strings.ServerResetCredentials, Strings.ServerResetConfirm)).ReturnsAsync(true);
        _page = new ServerConfigViewModel(_config, _server, _dialog.Object);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _server.StopAsync();
        _services.Dispose();
        _configuration.Dispose();
        _host.Dispose();
    }

    private void ConfigureEndpoint(int port = 0)
    {
        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, $$$"""{"Kestrel":{"Endpoints":{"local":{"Url":"http://127.0.0.1:{{{port}}}" } } } }""");
        _config.SetConfig(_config.GetConfig<ServerConfig>() with
        {
            SwitchOn = true,
            EnableCustomConfigurationFile = true,
            CustomConfigurationFilePath = path
        });
    }

    [TestMethod]
    public async Task PortConflict_LatePageEntryCanCopyBothValuesAndLoginAfterRetry()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ConfigureEndpoint(((IPEndPoint)listener.LocalEndpoint).Port);
        _server.Start();
        await _transition;
        Assert.IsTrue(_page.CanRetry);
        Assert.IsFalse(_page.CanOpenWebUI);
        Assert.IsFalse(_page.ShowCredentials);

        List<string> copied = [];
        _page.PageOpened(text =>
        {
            copied.Add(text);
            return Task.CompletedTask;
        });
        Assert.IsTrue(_page.ShowCredentials);
        await _page.CopyUserNameCommand.ExecuteAsync(null);
        await _page.CopyPasswordCommand.ExecuteAsync(null);
        Assert.HasCount(2, copied);
        Assert.IsTrue(copied[0] == _page.InitialUserName && copied[1] == _page.InitialPassword);
        var json = File.ReadAllText(_config.Path);
        Assert.IsFalse(copied.Any(value => json.Contains(value) || _page.StatusText.Contains(value)));

        listener.Stop();
        await _page.RetryCommand.ExecuteAsync(null);
        Assert.IsTrue(_page.CanOpenWebUI);
        Assert.IsFalse(_page.CanRetry);
        Assert.AreEqual(Strings.ServerRunning, _page.StatusText);
        using var client = new HttpClient { BaseAddress = new Uri(_page.WebDescription) };
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        Assert.AreEqual("embedded", await client.GetStringAsync(_page.WebDescription, Token));
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        var login = new { userName = copied[0], password = copied[1] };
        using var response = await client.PostAsJsonAsync("/api/session", login, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        var change = new { userName = "updated", newPassword = "changed" };
        using var changed = await client.PutAsJsonAsync("/api/account/initial-credentials", change, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.IsFalse(_page.ShowCredentials);
        Assert.IsEmpty(_page.InitialPassword);
    }

    [TestMethod]
    public async Task PageOpenDuringStartup_LeavingClearsCredentialsAndUnexpectedStopDisablesLink()
    {
        ConfigureEndpoint();
        _page.PageOpened(_ => Task.CompletedTask);
        _server.Start();
        await _transition;
        Assert.IsTrue(_page.ShowCredentials);
        _page.PageClosed();
        _page.PageOpened(_ => Task.CompletedTask);
        Assert.IsFalse(_page.ShowCredentials);
        Assert.IsEmpty(_page.InitialUserName);
        Assert.IsEmpty(_page.InitialPassword);

        Assert.IsNotNull(_server.Application);
        await _server.Application.StopAsync(Token);
        Assert.IsTrue(_page.CanRetry);
        Assert.AreEqual(Strings.ServerExited, _page.StatusText);
        Assert.IsTrue(_page.ServerEnable);
        Assert.IsFalse(_page.CanOpenWebUI);
        await _page.RetryCommand.ExecuteAsync(null);
        Assert.IsTrue(_page.CanOpenWebUI);
        Assert.IsFalse(_page.ShowCredentials);
        _page.ServerEnable = false;
        await _transition;
        Assert.AreEqual(Strings.ServerStopped, _page.StatusText);
        Assert.IsFalse(_page.CanRetry);
        Assert.IsFalse(_page.CanOpenWebUI);
    }

    [TestMethod]
    public async Task Upgrade_ClearsOnlyCommittedServerCredentialsAndKeepsHostEdits()
    {
        _config.SetNode(ServerConfig.ConfigKey, JsonNode.Parse("""{"UserName":"user","Password":"legacy","MaxHistoryCount":17}"""));
        _config.SetNode("Remote", JsonNode.Parse("""{"Password":"remote"}"""));
        _page.Port = "5678";
        _page.SavePort();
        ConfigureEndpoint();
        var data = Directory.CreateDirectory(Path.Combine(_host.Root, "server", "data"));
        var database = Path.Combine(data.FullName, "server.db");
        Directory.CreateDirectory(database);
        _server.Start();
        await _transition;
        Assert.IsTrue(_page.CanRetry);
        Assert.AreEqual("legacy", _config.GetNode(ServerConfig.ConfigKey)!["Password"]!.GetValue<string>());
        Directory.Delete(database);
        await _page.RetryCommand.ExecuteAsync(null);
        Assert.IsTrue(_page.CanOpenWebUI);
        _page.PageOpened(_ => Task.CompletedTask);
        Assert.IsFalse(_page.ShowCredentials);
        Assert.IsTrue(_host.Open().Check("user", "legacy"));
        using var db = _host.OpenDatabase();
        Assert.AreEqual(17u, db.UserHistorySettings.Single().MaxSavedHistoryCount);

        _page.ServerEnable = false;
        _page.ServerEnable = true;
        await _transition;
        Assert.IsTrue(_page.CanOpenWebUI);
        Assert.IsFalse(_page.CanRetry);
        Assert.IsFalse(_page.ShowCredentials);
        var saved = new ConfigBase(_config.Path);
        Assert.AreEqual((ushort)5678, saved.GetConfig<ServerConfig>().Port);
        Assert.IsNull(saved.GetNode(ServerConfig.ConfigKey)!["Password"]);
        Assert.AreEqual("remote", saved.GetNode("Remote")!["Password"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task Reset_CancelOrReplacedHostKeepsCredentialsAndDisablesRepeatedClicks()
    {
        ConfigureEndpoint();
        _server.Start();
        await _transition;
        _page.PageOpened(_ => Task.CompletedTask);
        var hash = _host.Owner().PasswordHash;
        var command = _page.ResetCredentialsCommand;
        foreach (var restart in new[] { false, true })
        {
            var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _dialog.Setup(d => d.ShowConfirmationAsync(Strings.ServerResetCredentials, Strings.ServerResetConfirm))
                .Returns(confirmation.Task);
            var pending = command.ExecuteAsync(null);
            Assert.IsFalse(command.CanExecute(null));
            if (restart)
                await _server.RestartAsync();
            confirmation.SetResult(restart);
            await pending;
            Assert.AreEqual(hash, _host.Owner().PasswordHash);
            Assert.IsTrue(command.CanExecute(null));
        }
        Assert.AreEqual(Strings.ServerResetChanged, _page.ResetMessage);
    }

    [TestMethod]
    public async Task Reset_AfterRetryReplacesCardUntilPasswordChange()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ConfigureEndpoint(((IPEndPoint)listener.LocalEndpoint).Port);
        var marker = Path.Combine(_host.Root, "reset-password");
        File.WriteAllText(marker, "");
        _server.Start();
        await _transition;
        _page.PageOpened(_ => Task.CompletedTask);
        Assert.IsTrue(_page.CanRetry);
        var previous = _page.InitialPassword;
        listener.Stop();
        await _page.RetryCommand.ExecuteAsync(null);
        Assert.IsNotNull(_server.Application);
        var app = _server.Application;
        var checker = AuthenticationTestHost.Credentials(app);
        Assert.IsTrue(checker.Check(_page.InitialUserName, previous));

        Action? delayed = null;
        var dispatcher = Mock.Get(_services.GetRequiredService<IThreadDispatcher>());
        dispatcher.Setup(d => d.RunOnMainThreadAsync(It.IsAny<Action>())).Returns((Action action) =>
        {
            if (delayed is null)
                delayed = action;
            else
                action();
            return Task.CompletedTask;
        });
        await _page.ResetCredentialsCommand.ExecuteAsync(null);
        Assert.IsNotNull(delayed);
        delayed();
        Assert.AreSame(app, _server.Application);
        Assert.IsTrue(_page.CanOpenWebUI);
        Assert.IsTrue(File.Exists(marker));
        Assert.IsTrue(_page.ShowCredentials && _page.InitialPassword != previous);
        Assert.IsEmpty(_page.ResetMessage);
        using var client = new HttpClient { BaseAddress = new Uri(_page.WebDescription) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        var login = new { userName = _page.InitialUserName, password = _page.InitialPassword };
        using var response = await client.PostAsJsonAsync("/api/session", login, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        var change = new { userName = "updated", newPassword = "changed" };
        using var changed = await client.PutAsJsonAsync("/api/account/initial-credentials", change, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.IsFalse(_page.ShowCredentials);
        Assert.IsEmpty(_page.InitialPassword);
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("invalid")]
    [DataRow("truncated")]
    [DataRow("altered")]
    public async Task DamagedHash_RejectsLoginsUntilOnlineReset(string damage)
    {
        var scenario = new PasswordRecoveryScenario(_host, Token);
        var hash = await scenario.PrepareAsync(damage);
        _config.SetNode(ServerConfig.ConfigKey, JsonNode.Parse("""{"UserName":"backup","Password":"different"}"""));
        ConfigureEndpoint();
        _server.Start();
        await _transition;
        _page.PageOpened(_ => Task.CompletedTask);
        Assert.IsTrue(_page.CanOpenWebUI);
        Assert.IsFalse(_page.ShowCredentials);
        var address = new Uri(_page.WebDescription);
        await scenario.AssertLockedOutAsync(address, hash);

        await _page.ResetCredentialsCommand.ExecuteAsync(null);
        Assert.IsTrue(_page.ShowCredentials);
        await scenario.AssertRecoveredAsync(address, _page.InitialUserName, _page.InitialPassword);
        Assert.IsFalse(_page.ShowCredentials);
    }

    [TestMethod]
    public async Task Reset_UpgradeLosesSyncUntilWebPasswordChangeAndRetainsFileHistoryAfterRestart()
    {
        _config.SetNode(ServerConfig.ConfigKey, JsonNode.Parse("""{"UserName":"user","Password":"legacy","MaxHistoryCount":17}"""));
        ConfigureEndpoint();
        _server.Start();
        await _transition;
        _page.PageOpened(_ => Task.CompletedTask);
        using var oldClient = new HttpClient { BaseAddress = new Uri(_page.WebDescription) };
        oldClient.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("user:legacy"u8));
        var path = Path.Combine(_host.Root, "saved.txt");
        File.WriteAllText(path, "attachment");
        var profile = await new FileProfile(path).ToProfileDto(Token);
        using var upload = await oldClient.PutAsync("/file/saved.txt", new StringContent("attachment"), Token);
        upload.EnsureSuccessStatusCode();
        using var saved = await oldClient.PutAsJsonAsync("/SyncClipboard.json", profile, Token);
        saved.EnsureSuccessStatusCode();

        await _page.ResetCredentialsCommand.ExecuteAsync(null);
        var name = _page.InitialUserName;
        var password = _page.InitialPassword;
        using var denied = await oldClient.GetAsync("/api/time", Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        await _server.RestartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(_page.WebDescription) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await client.PostAsJsonAsync("/api/session", new { userName = name, password }, Token);
        login.EnsureSuccessStatusCode();
        var invalid = new { userName = "updated", newPassword = password };
        using var failed = await client.PutAsJsonAsync("/api/account/initial-credentials", invalid, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode);
        client.DefaultRequestHeaders.Authorization = Basic(name, password);
        using var blocked = await client.GetAsync("/file/saved.txt", Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);

        client.DefaultRequestHeaders.Authorization = null;
        var change = new { userName = "updated", newPassword = "changed" };
        using var changed = await client.PutAsJsonAsync("/api/account/initial-credentials", change, Token);
        changed.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = Basic(change.userName, change.newPassword);
        Assert.AreEqual("attachment", await client.GetStringAsync("/file/saved.txt", Token));
        var current = await client.GetFromJsonAsync<ProfileDto>("/SyncClipboard.json", Token);
        Assert.AreEqual(profile.Hash, current?.Hash);
        using var db = _host.OpenDatabase();
        Assert.AreEqual(17u, db.UserHistorySettings.Single().MaxSavedHistoryCount);
        Assert.AreEqual(profile.Hash, db.HistoryRecords.Single(row => row.UserId == "default_user").Hash);

        static AuthenticationHeaderValue Basic(string userName, string secret) =>
            new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{secret}")));
    }

    [TestMethod]
    public void WebLink_PrefersHttpsAndUsesLocalAddressForWildcardListeners()
    {
        var address = EmbeddedService.LocalAddress(["http://127.0.0.1:5000", "https://[::]:5443"]);
        Assert.AreEqual(new Uri("https://localhost:5443/settings"), address);
        Assert.IsNull(EmbeddedService.LocalAddress(["http://example.com:5000", "http://user:pass@localhost:1234"]));
    }
}
