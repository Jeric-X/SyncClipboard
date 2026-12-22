using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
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
        var statuses = new ServiceStatusViewModel(dispatcher.Object);
        var tray = new Mock<ITrayIcon>();
        tray.Setup(t => t.SetStatusString(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback((string name, string status, bool error) => statuses.SetStatusString(name, status, error));
        _config = new ConfigManager(Path.Combine(_host.Root, "desktop.json"), _configuration.Upgrader);
        _services = new ServiceCollection().AddSingleton(_config).AddSingleton(dispatcher.Object)
            .AddSingleton(tray.Object).AddSingleton(Mock.Of<IContextMenu>()).AddSingleton(Mock.Of<ILogger>())
            .BuildServiceProvider();
        var site = Directory.CreateDirectory(Path.Combine(_host.Root, "site"));
        File.WriteAllText(Path.Combine(site.FullName, "index.html"), "embedded");
        _server = new EmbeddedService(_services, _host.Root, site.FullName);
        _page = new ServerConfigViewModel(_config, _server, statuses);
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
        Assert.IsTrue(_page.Status.IsError);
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
        Assert.IsFalse(copied.Any(value => json.Contains(value) || _page.Status.StatusString.Contains(value)));

        listener.Stop();
        await _page.RetryCommand.ExecuteAsync(null);
        Assert.IsTrue(_page.CanOpenWebUI);
        Assert.IsFalse(_page.Status.IsError);
        using var client = new HttpClient { BaseAddress = new Uri(_page.WebDescription) };
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        Assert.AreEqual("embedded", await client.GetStringAsync(_page.WebDescription, Token));
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        var login = new { userName = copied[0], password = copied[1] };
        using var response = await client.PostAsJsonAsync("/api/session", login, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        var change = new { currentPassword = copied[1], newPassword = "changed" };
        using var changed = await client.PutAsJsonAsync("/api/account/password", change, Token);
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
        Assert.IsTrue(_page.Status.IsError);
        Assert.IsTrue(_page.ServerEnable);
        Assert.IsFalse(_page.CanOpenWebUI);
        await _page.RetryCommand.ExecuteAsync(null);
        Assert.IsTrue(_page.CanOpenWebUI);
        Assert.IsFalse(_page.ShowCredentials);
        _page.ServerEnable = false;
        await _transition;
        Assert.AreEqual(Strings.ServerStopped, _page.Status.StatusString);
        Assert.IsFalse(_page.Status.IsError);
        Assert.IsFalse(_page.CanOpenWebUI);
    }

    [TestMethod]
    public async Task Upgrade_ClearsOnlyCommittedServerCredentialsAndKeepsHostEdits()
    {
        _config.SetNode(ServerConfig.ConfigKey, JsonNode.Parse("""{"UserName":"user","Password":"legacy","MaxHistoryCount":17}"""));
        _config.SetNode("Remote", JsonNode.Parse("""{"Password":"remote"}"""));
        _page.Port = "5678";
        _page.SavePortCommand.Execute(null);
        ConfigureEndpoint();
        var data = Directory.CreateDirectory(Path.Combine(_host.Root, "server", "data"));
        var database = Path.Combine(data.FullName, "server.db");
        Directory.CreateDirectory(database);
        _server.Start();
        await _transition;
        Assert.IsTrue(_page.Status.IsError);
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
        Assert.IsFalse(_page.Status.IsError);
        Assert.IsFalse(_page.ShowCredentials);
        var saved = new ConfigBase(_config.Path);
        Assert.AreEqual((ushort)5678, saved.GetConfig<ServerConfig>().Port);
        Assert.IsNull(saved.GetNode(ServerConfig.ConfigKey)!["Password"]);
        Assert.AreEqual("remote", saved.GetNode("Remote")!["Password"]!.GetValue<string>());
    }

    [TestMethod]
    public void WebLink_PrefersHttpsAndUsesLocalAddressForWildcardListeners()
    {
        var address = EmbeddedService.LocalAddress(["http://127.0.0.1:5000", "https://[::]:5443"]);
        Assert.AreEqual(new Uri("https://localhost:5443/settings"), address);
        Assert.IsNull(EmbeddedService.LocalAddress(["http://example.com:5000", "http://user:pass@localhost:1234"]));
    }
}
