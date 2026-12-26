using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Json;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class DatabaseCredentialCheckerTests
{
    private readonly AuthenticationTestHost _host = new();
    private string LegacyPath => _host.LegacyPath;
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    [TestMethod]
    [TestCategory("PlatformLinux")]
    [TestCategory("PlatformMacOS")]
    [DataRow(false)]
    [DataRow(true)]
    public void NewDatabase_RestrictsAccountDataToOwner(bool upgrade)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Requires Unix file permissions.");
            return;
        }

        static SqliteConnection CreateConnection(string path) => new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());

        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;
        var server = Path.Combine(_host.Root, "server");
        var data = Path.Combine(server, "data");
        var legacy = Path.Combine(data, "history.db");
        var current = Path.Combine(data, "server.db");
        if (upgrade)
        {
            Directory.CreateDirectory(data);
            using var old = CreateConnection(legacy);
            old.Open();
            using var command = old.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL";
            command.ExecuteNonQuery();
            File.SetUnixFileMode(legacy, fileMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        Assert.IsTrue(_host.Open("user", "secret").Check("user", "secret"));
        if (upgrade)
        {
            Assert.AreEqual(directoryMode, File.GetUnixFileMode(legacy));
        }
        else
        {
            Assert.AreEqual(directoryMode, File.GetUnixFileMode(server));
            Assert.AreEqual(directoryMode, File.GetUnixFileMode(data));
        }

        using var connection = CreateConnection(current);
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "PRAGMA journal_mode";
        Assert.AreEqual("wal", query.ExecuteScalar());
        foreach (var path in new[] { current, current + "-wal", current + "-shm" })
            Assert.AreEqual(fileMode, File.GetUnixFileMode(path), path);
    }

    [TestMethod]
    public void SamePassword_HasDifferentHashesAndSurvivesRestart()
    {
        const string password = "example:password";
        using var other = new AuthenticationTestHost();
        _host.Open("user", password);
        other.Open("user", password);
        var hash = _host.Owner().PasswordHash;
        Assert.AreNotEqual(password, hash);
        Assert.AreNotEqual(hash, other.Owner().PasswordHash);

        var checker = _host.Open("replacement", "different");
        Assert.IsTrue(checker.Check("user", password));
        Assert.IsFalse(checker.Check("wrong", password));
        Assert.IsFalse(checker.Check("user", "example"));
        Assert.IsFalse(checker.Check("replacement", "different"));
        Assert.AreEqual(hash, _host.Owner().PasswordHash);
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("invalid")]
    [DataRow("truncated")]
    [DataRow("altered")]
    public async Task DamagedHash_RejectsLoginsUntilExplicitFileReset(string damage)
    {
        var token = TestContext.CancellationTokenSource.Token;
        var scenario = new PasswordRecoveryScenario(_host, token);
        var hash = await scenario.PrepareAsync(damage);
        using var output = new StringWriter();
        await using (var app = _host.Configure("backup", "different", output))
        {
            await app.StartAsync(token);
            Assert.AreEqual(0, output.GetStringBuilder().Length);
            await scenario.AssertLockedOutAsync(new Uri(app.Urls.Single()), hash);
            await app.StopAsync(token);
        }

        File.WriteAllText(Path.Combine(_host.Root, "reset-password"), "");
        await using var reset = _host.Configure(output: output);
        await reset.StartAsync(token);
        var (name, password) = StandaloneAccountResetTests.ReadCredentials(output.ToString());
        await scenario.AssertRecoveredAsync(new Uri(reset.Urls.Single()), name, password);
    }

    [TestMethod]
    public async Task Restart_LocalCredentialCheckUsesOnlyOwnerAndPreservesStoredPolicies()
    {
        File.WriteAllText(LegacyPath, """
            {"AppSettings":{"UserName":"owner","Password":"legacy","MaxSavedHistoryCount":12,
                "HistoryRetentionMinutes":90,"ProtectTaggedRecords":false,"ProtectTitledRecords":true}}
            """);
        _host.Open();
        using var db = _host.OpenDatabase();
        db.Users.Add(new UserEntity
        {
            UserId = "another",
            UserName = "another",
            PasswordHash = _host.Owner().PasswordHash,
            PasswordChangeRequired = false
        });
        db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = "another" });
        db.SaveChanges();

        File.WriteAllText(LegacyPath, """
            {"AppSettings":{"MaxSavedHistoryCount":"invalid","ProtectTitledRecords":false}}
            """);
        await using var app = _host.Configure("replacement", "different");
        var checker = app.Services.GetRequiredService<ICredentialChecker>();
        Assert.IsTrue(checker.Check("owner", "legacy"));
        Assert.IsFalse(checker.Check("another", "legacy"));
        Assert.IsFalse(checker.Check("replacement", "different"));
        using var reopened = _host.OpenDatabase();
        var settings = reopened.UserHistorySettings.Single(row => row.UserId == "default_user");
        Assert.AreEqual(12u, settings.MaxSavedHistoryCount);
        Assert.AreEqual(90u, settings.HistoryRetentionMinutes);
        Assert.IsFalse(settings.ProtectTaggedRecords);
        Assert.IsTrue(settings.ProtectTitledRecords);
    }

    private static (string Name, string Password) ReadGeneratedCredentials(StringWriter output)
    {
        using var reader = new StringReader(output.ToString());
        var name = reader.ReadLine();
        var password = reader.ReadLine();
        Assert.IsTrue(name is not null && name.StartsWith("Initial username: ", StringComparison.Ordinal));
        Assert.IsTrue(password is not null && password.StartsWith("Initial password: ", StringComparison.Ordinal));
        Assert.AreEqual(-1, reader.Peek());
        return (name["Initial username: ".Length..], password["Initial password: ".Length..]);
    }

    [TestMethod]
    public void FreshInstances_GenerateDifferentNamesAndPasswords()
    {
        using var first = new StringWriter();
        using var second = new StringWriter();
        _host.Open(output: first);
        using var other = new AuthenticationTestHost();
        other.Open(output: second);
        var (firstName, firstPassword) = ReadGeneratedCredentials(first);
        var (secondName, secondPassword) = ReadGeneratedCredentials(second);
        Assert.IsTrue(firstName != secondName && firstPassword != secondPassword);
    }

    [TestMethod]
    [DataRow("bad:name", null, "':'")]
    [DataRow("bad\tname", null, "U+0009")]
    [DataRow("u\u200Bser", "secret", "U+200B")]
    public void UnsupportedUserNameCharacter_IdentifiesCharacterWithoutPrintingCredentials(
        string name, string? password, string character)
    {
        using var output = new StringWriter();
        var error = Assert.ThrowsExactly<InvalidDataException>(() => _host.Open(name, password, output));
        Assert.Contains("SYNCCLIPBOARD_USERNAME", error.Message);
        Assert.Contains(character, error.Message);
        Assert.DoesNotContain(name, error.Message);
        Assert.AreEqual(0, output.GetStringBuilder().Length);
    }

    [TestMethod]
    [DataRow("", null)]
    [DataRow(" ", null)]
    [DataRow(" user", null)]
    [DataRow("user\u3000", "secret")]
    [DataRow("u\u2060ser", null)]
    [DataRow("\r\n", "secret")]
    [DataRow("user", "\n")]
    [DataRow(null, "")]
    [DataRow(null, " ")]
    public void InvalidExplicitValue_FailsWithoutPrintingCredentials(string? name, string? password)
    {
        using var output = new StringWriter();
        Assert.ThrowsExactly<InvalidDataException>(() => _host.Open(name, password, output));
        Assert.AreEqual(0, output.GetStringBuilder().Length);
    }

    [TestMethod]
    [DataRow("""{"AppSettings":{"UserName":"old"}}""")]
    [DataRow("""{"AppSettings":{"Password":null}}""")]
    public void IncompleteLegacyInstance_RequiresRecovery(string legacy)
    {
        File.WriteAllText(LegacyPath, legacy);

        using var output = new StringWriter();
        Assert.ThrowsExactly<InvalidDataException>(() => _host.Open("specified", null, output));
        Assert.AreEqual(0, output.GetStringBuilder().Length);
    }

    [TestMethod]
    public async Task NewInstallation_WebLoginAcceptsSingleLineCredentialsAfterRestart()
    {
        using var output = new StringWriter();
        _host.Open("us\rer\n", " pa\nss word \r\n", output);
        Assert.AreEqual(0, output.GetStringBuilder().Length);

        var token = TestContext.CancellationTokenSource.Token;
        await using var app = _host.Configure();
        await app.StartAsync(token);
        using var browser = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        browser.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        var credentials = new { userName = "user", password = " pass word " };
        using var login = await browser.PostAsJsonAsync("/api/session", credentials, token);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
        var change = new { userName = "updated", newPassword = "replacement" };
        using var changed = await browser.PutAsJsonAsync("/api/account/initial-credentials", change, token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
    }

    [TestMethod]
    public void NewInstallation_Accepts64UnicodeCodePoints()
    {
        var name = new string('名', 63) + "😀";
        using var output = new StringWriter();
        var initial = _host.Open(name, "specified", output);
        Assert.IsTrue(initial.Check(name, "specified"));
        Assert.AreEqual(0, output.GetStringBuilder().Length);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("specified")]
    public async Task NewInstallation_Over64UnicodeCodePoints_GeneratesBothCredentialsOnce(string? suppliedPassword)
    {
        var name = new string('名', 64) + "😀";
        using var output = new StringWriter();
        var initial = _host.Open(name, suppliedPassword, output);
        var (userName, password) = ReadGeneratedCredentials(output);
        Assert.IsTrue(userName != name && password != suppliedPassword);
        Assert.IsTrue(initial.Check(userName, password));
        Assert.IsTrue(initial.PasswordChangeRequired);

        output.GetStringBuilder().Clear();
        var token = TestContext.CancellationTokenSource.Token;
        await using var app = _host.Configure(name, suppliedPassword, output);
        await app.StartAsync(token);
        Assert.AreEqual(0, output.GetStringBuilder().Length);
        using var browser = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        browser.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await browser.PostAsJsonAsync("/api/session", new { userName, password }, token);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
        var change = new { userName = "updated", newPassword = "replacement" };
        using var changed = await browser.PutAsJsonAsync("/api/account/initial-credentials", change, token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
    }

    [TestMethod]
    public void EnvironmentCredentials_WinOnceEvenWithOldVolumeTemplate()
    {
        File.WriteAllText(LegacyPath, """{"AppSettings":{"UserName":"your_username","Password":"your_password"}}""");
        var checker = _host.Open("env", "old:secret");
        Assert.IsTrue(checker.Check("env", "old:secret"));

        File.WriteAllText(LegacyPath, """{"AppSettings":{"UserName":"file","Password":"new"}}""");
        var restarted = _host.Open("changed", "different");
        Assert.IsTrue(restarted.Check("env", "old:secret"));
        Assert.IsTrue(restarted.PasswordChangeRequired);
        Assert.IsFalse(restarted.Check("changed", "different"));
        Assert.IsFalse(restarted.Check("file", "new"));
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
        Assert.ThrowsExactly<InvalidDataException>(() => _host.Open());
        Assert.AreEqual(invalid, File.ReadAllText(LegacyPath));

        File.WriteAllText(LegacyPath, json);
        var checker = _host.Open("ignored", null);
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
        var restarted = _host.Open();
        Assert.IsTrue(restarted.Check("admin", "old:secret"));
        Assert.IsTrue(restarted.PasswordChangeRequired);

        using var other = new AuthenticationTestHost();
        File.Copy(LegacyPath, other.LegacyPath);
        Assert.ThrowsExactly<InvalidDataException>(() => other.Open());
    }

    [TestMethod]
    public void NumericConfigurationPassword_IsImportedAndCleared()
    {
        File.WriteAllText(LegacyPath, """{"AppSettings":{"Password":123456789}}""");
        Assert.IsTrue(_host.Open().Check("admin", "123456789"));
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
            Assert.IsTrue(_host.Open().Check("your_username", "custom"));
            Assert.AreEqual(json, File.ReadAllText(LegacyPath));
            Assert.IsTrue(File.GetAttributes(LegacyPath).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetAttributes(LegacyPath, FileAttributes.Normal);
        }

        File.WriteAllText(LegacyPath, """{"AppSettings":{"UserName":"other","Password":"replacement"}}""");
        Assert.IsTrue(_host.Open().Check("your_username", "custom"));
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("user", null)]
    [DataRow(null, "example:password")]
    [DataRow("user", "example:password")]
    public async Task NewInstallation_OfficialClientRequiresChangedPasswordAfterRestart(string? name, string? password)
    {
        using var output = new StringWriter();
        var initial = _host.Open(name, password, output);
        var lines = output.ToString().Split(Environment.NewLine);
        name ??= lines[0]["Initial username: ".Length..];
        password ??= lines[1]["Initial password: ".Length..];
        Assert.IsTrue(initial.PasswordChangeRequired);
        var token = TestContext.CancellationTokenSource.Token;
        output.GetStringBuilder().Clear();
        await using var app = _host.Configure(output: output);
        await app.StartAsync(token);
        Assert.AreEqual(0, output.GetStringBuilder().Length);

        var config = Mock.Of<IAppConfig>(c => c.AppStringId == "SyncClipboardTests/" && c.AppVersion == "1.0");
        using var adapter = new OfficialAdapter(Mock.Of<ILogger>(), config);
        var account = new OfficialConfig { RemoteURL = app.Urls.Single(), UserName = name, Password = password };
        adapter.SetConfig(account, new());
        var blocked = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => adapter.TestConfigurationAsync(token));
        Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);

        using var browser = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        browser.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await browser.PostAsJsonAsync("/api/session", new { userName = name, password }, token);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
        var change = new { userName = "updated", newPassword = "new:password" };
        using var changed = await browser.PutAsJsonAsync("/api/account/initial-credentials", change, token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);

        account = account with { UserName = change.userName, Password = change.newPassword };
        adapter.SetConfig(account, new());
        await adapter.TestConfigurationAsync(token);
        await adapter.SetProfileAsync(new ProfileDto { Text = "sync after restart" }, token);
        Assert.AreEqual("sync after restart", (await adapter.GetProfileAsync(token))?.Text);

        adapter.SetConfig(account with { Password = account.Password + ":suffix" }, new());
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => adapter.TestConfigurationAsync(token));
        Assert.AreEqual(HttpStatusCode.Unauthorized, error.StatusCode);
    }
}
