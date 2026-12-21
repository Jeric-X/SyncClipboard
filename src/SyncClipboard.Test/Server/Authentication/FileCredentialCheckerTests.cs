using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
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
    private string LegacyPath => Path.Combine(_root.FullName, "appsettings.json");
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
    [DataRow(null, null)]
    [DataRow(null, "secret")]
    [DataRow("user", null)]
    [DataRow("user:name", "secret")]
    [DataRow("user", " ")]
    public void InvalidInitialCredentials_CanRetry(string? name, string? password)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => FileCredentialChecker.Open(_root.FullName, name, password));
        Assert.IsFalse(File.Exists(SettingsPath));
        var checker = FileCredentialChecker.Open(_root.FullName, "user", "secret");
        Assert.IsTrue(checker.Check("user", "secret"));
    }

    private FileCredentialChecker OpenStandalone(string? name = null, string? password = null,
        string? initialName = null, string? initialPassword = null)
    {
        using var configuration = new ConfigurationManager();
        configuration.AddJsonFile(LegacyPath, optional: true, reloadOnChange: false);
        return StandaloneCredentials.Open(_root.FullName, configuration, key => key switch
        {
            "SYNCCLIPBOARD_USERNAME" => name,
            "SYNCCLIPBOARD_PASSWORD" => password,
            "SYNCCLIPBOARD_INITIAL_USERNAME" => initialName,
            "SYNCCLIPBOARD_INITIAL_PASSWORD" => initialPassword,
            _ => null
        });
    }

    [TestMethod]
    public void LegacyEnvironment_WinsOnceEvenWithOldVolumeTemplate()
    {
        File.WriteAllText(LegacyPath, """{"AppSettings":{"UserName":"your_username","Password":"your_password"}}""");
        var checker = OpenStandalone("env", "old:secret");
        Assert.IsTrue(checker.Check("env", "old:secret"));
        Assert.DoesNotContain("old:secret", File.ReadAllText(SettingsPath));

        File.WriteAllText(LegacyPath, """{"AppSettings":{"UserName":"file","Password":"new"}}""");
        var restarted = OpenStandalone("changed", "different", "initial", "another");
        Assert.IsTrue(restarted.Check("env", "old:secret"));
        Assert.IsTrue(restarted.PasswordChangeRequired);
        Assert.IsFalse(restarted.Check("changed", "different"));
        Assert.IsFalse(restarted.Check("initial", "another"));
        Assert.IsFalse(restarted.Check("file", "new"));
    }

    [TestMethod]
    public void ExplicitSetup_TakesPriorityAndDoesNotRequirePasswordChange()
    {
        var checker = OpenStandalone("env", "secret", "owner", "custom");
        Assert.IsTrue(checker.Check("owner", "custom"));
        Assert.IsFalse(OpenStandalone().PasswordChangeRequired);
    }

    [TestMethod]
    public void InvalidInitialSetup_DoesNotFallBackToLegacyCredentials()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => OpenStandalone("env", "secret", "owner"));
        Assert.IsFalse(File.Exists(SettingsPath));
    }

    [TestMethod]
    public void LegacyConfiguration_CanRetryAndOnlyClearsImportedPassword()
    {
        const string json = """
            {
              // Keep deployment settings
              "appSettings": { "UserName": "admin", "PASSWORD": "old\u003Asecret", "MaxSavedHistoryCount": 12, },
              "Other": { "Password": "unrelated" }
            }
            """;
        var invalid = json.Replace("admin", "invalid:name");
        File.WriteAllText(LegacyPath, invalid);
        Assert.ThrowsExactly<InvalidDataException>(() => OpenStandalone());
        Assert.AreEqual(invalid, File.ReadAllText(LegacyPath));
        Assert.IsFalse(File.Exists(SettingsPath));

        File.WriteAllText(LegacyPath, json);
        var checker = OpenStandalone("ignored", null);
        Assert.IsTrue(checker.Check("admin", "old:secret"));
        var cleaned = File.ReadAllText(LegacyPath);
        Assert.Contains("// Keep deployment settings", cleaned);
        Assert.Contains("\"MaxSavedHistoryCount\": 12", cleaned);
        Assert.Contains("\"Password\": \"unrelated\"", cleaned);
        using var legacy = new ConfigurationManager();
        legacy.AddJsonFile(LegacyPath);
        // A rolled-back server uses "admin" for null and never passes a colon through Basic authentication.
        Assert.AreNotEqual("old:secret", legacy["AppSettings:Password"]);
        Assert.Contains(":", legacy["AppSettings:Password"] ?? "admin");
        var restarted = OpenStandalone();
        Assert.IsTrue(restarted.Check("admin", "old:secret"));
        Assert.IsTrue(restarted.PasswordChangeRequired);

        File.Delete(SettingsPath);
        Assert.ThrowsExactly<InvalidDataException>(() => OpenStandalone());
    }

    [TestMethod]
    public void NumericConfigurationPassword_IsImportedAndCleared()
    {
        File.WriteAllText(LegacyPath, """{"AppSettings":{"Password":123456789}}""");
        Assert.IsTrue(OpenStandalone().Check("admin", "123456789"));
        Assert.DoesNotContain("123456789", File.ReadAllText(LegacyPath));
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    [TestCategory("PlatformLinux")]
    [TestCategory("PlatformMacOS")]
    public void ReadOnlyConfiguration_IsImportedWithoutReplacement()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires read-only file attribute support.");

        const string json = """{"AppSettings":{"UserName":"your_username","Password":"custom"}}""";
        File.WriteAllText(LegacyPath, json);
        File.SetAttributes(LegacyPath, FileAttributes.ReadOnly);
        try
        {
            Assert.IsTrue(OpenStandalone().Check("your_username", "custom"));
            Assert.AreEqual(json, File.ReadAllText(LegacyPath));
            Assert.IsTrue(File.GetAttributes(LegacyPath).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetAttributes(LegacyPath, FileAttributes.Normal);
        }

        File.WriteAllText(LegacyPath, """{"AppSettings":{"UserName":"other","Password":"replacement"}}""");
        Assert.IsTrue(OpenStandalone().Check("your_username", "custom"));
    }

    [TestMethod]
    public async Task OfficialClient_AuthenticatesWithFullPasswordAfterRestart()
    {
        const string password = "example:password";
        OpenStandalone("user", password);
        var checker = OpenStandalone();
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
