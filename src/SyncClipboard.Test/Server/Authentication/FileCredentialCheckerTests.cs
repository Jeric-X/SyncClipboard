using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using System.Net;
using System.Text.Json;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class FileCredentialCheckerTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string SettingsPath => Path.Combine(_root.FullName, "server-settings.json");
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    [TestMethod]
    public void SamePassword_HasDifferentHashesAndSurvivesRestart()
    {
        const string password = "example:password";
        var other = _root.CreateSubdirectory("other");
        FileCredentialChecker.Open(_root.FullName, "user", password);
        FileCredentialChecker.Open(other.FullName, "user", password);

        var saved = File.ReadAllText(SettingsPath);
        var second = File.ReadAllText(Path.Combine(other.FullName, "server-settings.json"));
        Assert.DoesNotContain(password, saved);
        Assert.AreNotEqual(JsonSerializer.Deserialize<JsonElement>(saved).GetProperty("PasswordHash").GetString(),
            JsonSerializer.Deserialize<JsonElement>(second).GetProperty("PasswordHash").GetString());

        var checker = FileCredentialChecker.Open(_root.FullName, "replacement", "different");
        Assert.IsNotNull(checker);
        Assert.IsTrue(checker.Check("user", password));
        Assert.IsFalse(checker.Check("wrong", password));
        Assert.IsFalse(checker.Check("user", "example"));
        Assert.IsFalse(checker.Check("replacement", "different"));
        Assert.AreEqual(saved, File.ReadAllText(SettingsPath));
    }

    [TestMethod]
    [DataRow("{")]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("""{"UserName":"user","PasswordHash":"bad hash"}""")]
    [DataRow("""{"UserName":"user","PasswordHash":"AQID"}""")]
    public void DamagedFile_BlocksStartupEvenWithInitialCredentials(string content)
    {
        File.WriteAllText(SettingsPath, content);
        var exception = Assert.ThrowsExactly<InvalidDataException>(() =>
            FileCredentialChecker.Open(_root.FullName, "user", "secret"));
        Assert.Contains("server-settings.json", exception.Message);
        Assert.AreEqual(content, File.ReadAllText(SettingsPath));
    }

    [TestMethod]
    [DataRow(null, "secret")]
    [DataRow("user", null)]
    [DataRow("user:name", "secret")]
    [DataRow("user", " ")]
    public void InvalidInitialCredentials_CanRetry(string? name, string? password)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => FileCredentialChecker.Open(_root.FullName, name, password));
        Assert.IsFalse(File.Exists(SettingsPath));
        var checker = FileCredentialChecker.Open(_root.FullName, "user", "secret");
        Assert.IsNotNull(checker);
        Assert.IsTrue(checker.Check("user", "secret"));
    }

    [TestMethod]
    public async Task OfficialClient_AuthenticatesWithFullPasswordAfterRestart()
    {
        const string password = "example:password";
        FileCredentialChecker.Open(_root.FullName, "user", password);
        var checker = FileCredentialChecker.Open(_root.FullName, null, null);
        Assert.IsNotNull(checker);
        var token = TestContext.CancellationTokenSource.Token;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<ICredentialChecker>(checker);
        builder.Services.AddAuthentication("Basic")
            .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>("Basic", null);
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.MapMethods("/", ["PROPFIND"], () => "OK").RequireAuthorization();
        app.MapGet("/api/capabilities", () => new { HistorySync = true }).RequireAuthorization();
        await app.StartAsync(token);

        var config = Mock.Of<IAppConfig>(c => c.AppStringId == "SyncClipboardTests/" && c.AppVersion == "1.0");
        using var adapter = new OfficialAdapter(Mock.Of<ILogger>(), config);
        var account = new OfficialConfig { RemoteURL = app.Urls.Single(), UserName = "user", Password = password };
        adapter.SetConfig(account, new());
        await adapter.TestConfigurationAsync(token);

        adapter.SetConfig(account with { Password = password + ":suffix" }, new());
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => adapter.TestConfigurationAsync(token));
        Assert.AreEqual(HttpStatusCode.Unauthorized, error.StatusCode);
    }
}
