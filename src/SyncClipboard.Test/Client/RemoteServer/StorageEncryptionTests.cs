using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.RemoteServer.Adapter.S3Server;
using SyncClipboard.Core.RemoteServer.Adapter.WebDavServer;
using SyncClipboard.Core.Utilities.Web;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Client.Encryption;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncClipboard.Test.Client.RemoteServer;

[TestClass]
public sealed class StorageEncryptionTests
{
    private const string Config = "SyncClipboard.encryption.json";
    private const string Current = "SyncClipboard.json";
    private static readonly string Orphan = "file/" + new string('a', 64) + ".sc";
    private static readonly EncryptionMode Mode = new(true, Check: "check", Salt: "AAECAwQFBgcICQoLDA0ODw==");
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    public async Task FactoryKeepsTheConnectionOnUnlockAndReusesTheKeyOnReconnect()
    {
        using var fixture = new EncryptionSettingsTests.Fixture();
        await fixture.Server.RefreshAsync();
        await fixture.Server.UnlockAsync("first password", false);
        var state = new EncryptedState(fixture.Remote.Mode);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapMethods("/file", ["MKCOL"], () => Results.Ok());
        app.MapGet("/" + Config, () => state);
        await app.StartAsync(Token);

        var type = WebDavConfig.ConfigTypeName;
        var settings = new WebDavConfig { RemoteURL = app.Urls.Single(), RequireEndToEndEncryption = true };
        fixture.Accounts.SetConfig("1", type, settings);
        fixture.Accounts.SelectAccount(new AccountConfig { AccountType = type, AccountId = "1" },
            AccountManager.AccountSelectionOrigin.Manual);
        using var manager = new EncryptionManager(fixture.Config);
        var logger = Mock.Of<ILogger>();
        var appConfig = Mock.Of<IAppConfig>(c => c.AppStringId == "Tests/" && c.AppVersion == "1.0");
        using var services = new ServiceCollection()
            .AddSingleton(fixture.Config).AddSingleton(fixture.Accounts).AddSingleton(manager)
            .AddSingleton(logger).AddSingleton(Mock.Of<ITrayIcon>()).AddSingleton(Mock.Of<IProfileEnv>())
            .AddKeyedSingleton<ServerAdapterFactory>(type, (_, _) => _ => new WebDavAdapter(logger, appConfig))
            .BuildServiceProvider();
        using var factory = new RemoteClipboardServerFactory(services);
        var server = factory.Current;
        var encryption = server.Encryption!;
        await encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Locked, manager.Status);
        await encryption.UnlockAsync("first password", false);
        Assert.AreSame(server, factory.Current);
        Assert.IsNotNull(await server.Encryption!.GetCipherAsync(Token));

        factory.ResetCurrentServer();
        Assert.AreNotSame(server, factory.Current);
        Assert.IsNotNull(await factory.Current.Encryption!.GetCipherAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SetupAndReset_RecognizeACommittedConfigOnConditionalRetry(bool s3)
    {
        using var storage = new StorageStub { ReportConflictAfterWrite = true };
        using var device = new Device(storage, s3, encryptionEnabled: true);
        await device.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionChangeResult.Applied, await device.Encryption.UnlockAsync("first password", false));
        await device.Manager.LockAsync();
        var result = await device.Encryption.ResetStorageEncryptionAsync("second password", false, () => Task.FromResult(true));
        Assert.AreEqual(EncryptionChangeResult.Applied, result);
        storage.ReportConflictAfterWrite = false;
        await device.Server.SetProfileAsync(new TextProfile("recovered"), cancellationToken: Token);

        using var other = new Device(storage, s3, encryptionEnabled: true);
        await other.Encryption.RefreshAsync();
        await other.Encryption.UnlockAsync("second password", false);
        Assert.AreEqual("recovered", (await other.Server.GetProfileAsync(Token)).DisplayText);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Initialize_CreatesPublicParametersWithoutOverwritingExistingData(bool s3)
    {
        using var storage = new StorageStub();
        storage.Files[Current] = "legacy"u8.ToArray();
        storage.Files[Orphan] = "encrypted attachment"u8.ToArray();
        var target = storage.CreateAdapter(s3, encryptionEnabled: true);
        using var adapter = (IDisposable)target;
        Assert.IsTrue(target.IsStorage);
        Assert.AreEqual(new EncryptionMode(), await target.ReadModeAsync(Token));
        Assert.AreEqual(EncryptionChangeResult.Applied, await target.InitializeModeAsync(Mode, Token));
        Assert.AreEqual(Mode, await target.ReadModeAsync(Token));
        var conflict = await target.InitializeModeAsync(Mode with { Check = "other-check" }, Token);
        Assert.AreEqual(EncryptionChangeResult.Changed, conflict);
        Assert.AreEqual(Mode, await target.ReadModeAsync(Token));
        Assert.AreEqual("legacy", Encoding.UTF8.GetString(storage.Files[Current]));
        Assert.AreEqual("encrypted attachment", Encoding.UTF8.GetString(storage.Files[Orphan]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Initialize_ConcurrentCreateDoesNotOverwriteWinningConfig(bool s3)
    {
        using var storage = new StorageStub();
        var target = storage.CreateAdapter(s3, encryptionEnabled: true);
        using var adapter = (IDisposable)target;
        var winner = Mode with { Check = "winning-check" };
        storage.BeforeWrite = () => storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(winner));
        Assert.AreEqual(EncryptionChangeResult.Changed, await target.InitializeModeAsync(Mode, Token));
        Assert.AreEqual(winner, await target.ReadModeAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadMode_ExistingInvalidConfigIsNotLegacy(bool s3)
    {
        using var storage = new StorageStub();
        var target = storage.CreateAdapter(s3, encryptionEnabled: true);
        using var adapter = (IDisposable)target;
        storage.Files[Config] = "{}"u8.ToArray();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => target.ReadModeAsync(Token));
        storage.Files[Config] = "{"u8.ToArray();
        await Assert.ThrowsAsync<JsonException>(() => target.ReadModeAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeleteState_OnlyRemovesTheConfirmedConfig(bool s3)
    {
        using var storage = new StorageStub();
        var target = storage.CreateAdapter(s3, encryptionEnabled: false);
        using var adapter = (IDisposable)target;
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        storage.Files[Current] = "legacy"u8.ToArray();
        storage.Files[Orphan] = "encrypted attachment"u8.ToArray();
        var snapshot = await target.ReadStateAsync(Token);
        Assert.IsNotNull(snapshot?.Version);

        Assert.IsTrue(await target.DeleteStateAsync(snapshot.Version, Token));
        Assert.IsNull(await target.ReadStateAsync(Token));
        Assert.IsTrue(storage.Files.ContainsKey("file/"));
        Assert.AreEqual("legacy", Encoding.UTF8.GetString(storage.Files[Current]));
        Assert.AreEqual("encrypted attachment", Encoding.UTF8.GetString(storage.Files[Orphan]));
        Assert.IsFalse(await target.DeleteStateAsync(snapshot.Version, Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeleteState_ConflictOrUnsupportedConditionalDeleteNeverFallsBackToPlainDelete(bool s3)
    {
        using var storage = new StorageStub();
        var target = storage.CreateAdapter(s3, encryptionEnabled: false);
        using var adapter = (IDisposable)target;
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        var snapshot = await target.ReadStateAsync(Token);
        Assert.IsNotNull(snapshot?.Version);

        storage.ConditionalDeleteError = HttpStatusCode.Conflict;
        Assert.IsFalse(await target.DeleteStateAsync(snapshot.Version, Token));
        storage.ConditionalDeleteError = HttpStatusCode.NotImplemented;
        if (s3)
            await Assert.ThrowsAsync<AmazonS3Exception>(() => target.DeleteStateAsync(snapshot.Version, Token));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => target.DeleteStateAsync(snapshot.Version, Token));

        Assert.AreEqual(2, storage.DeleteAttempts);
        Assert.AreEqual(Mode, await target.ReadModeAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearStorage_RejectsStaleConfirmationWithoutRetryingOnTheNewVersion(bool s3)
    {
        using var storage = new StorageStub();
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        using var device = new Device(storage, s3, encryptionEnabled: false);
        await device.Encryption.RefreshAsync();
        var newer = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode with { Check = "another-device" }));
        var result = await device.Encryption.ClearStorageEncryptionAsync(() =>
        {
            storage.Files[Config] = newer;
            storage.Version = "\"new-version\"";
            return Task.FromResult(true);
        });

        Assert.AreEqual(EncryptionChangeResult.Changed, result);
        CollectionAssert.AreEqual(newer, storage.Files[Config]);
        Assert.AreEqual(1, storage.DeleteAttempts);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearStorage_AccountChangeDuringConfirmationLeavesTheOriginalDirectoryIntact(bool s3)
    {
        using var storage = new StorageStub();
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        using var other = new StorageStub();
        var next = other.CreateAdapter(!s3, encryptionEnabled: false);
        using var adapter = (IDisposable)next;
        using var device = new Device(storage, s3, encryptionEnabled: false);
        await device.Encryption.RefreshAsync();
        var result = await device.Encryption.ClearStorageEncryptionAsync(async () =>
        {
            device.Encryption.Deactivate();
            var replacement = new ServerEncryption(next, device.Manager);
            replacement.Activate(null);
            await replacement.RefreshAsync();
            return true;
        });

        Assert.AreEqual(EncryptionChangeResult.Changed, result);
        Assert.AreEqual(EncryptionStatus.Plain, device.Manager.Status);
        Assert.AreEqual(0, storage.DeleteAttempts);
        Assert.AreEqual(0, other.DeleteAttempts);
        Assert.IsTrue(storage.Files.ContainsKey(Config));
    }

    [TestMethod]
    [DataRow(false, null)]
    [DataRow(true, null)]
    [DataRow(false, "W/\"weak\"")]
    [DataRow(true, "W/\"weak\"")]
    public async Task ClearStorage_RequiresStrongVersionBeforePrompting(bool s3, string? version)
    {
        using var storage = new StorageStub { Version = version };
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        using var device = new Device(storage, s3, encryptionEnabled: false);
        await device.Encryption.RefreshAsync();
        var result = await device.Encryption.ClearStorageEncryptionAsync(() =>
            throw new AssertFailedException("The configuration cannot be deleted safely."));

        Assert.AreEqual(EncryptionChangeResult.MissingVersion, result);
        Assert.AreEqual(0, storage.DeleteAttempts);
        Assert.IsTrue(storage.Files.ContainsKey(Config));
    }

    private static void SelectStorageAccount(EncryptionSettingsTests.Fixture fixture, IEncryptedStorageAdapter target, bool s3)
    {
        var type = s3 ? S3Config.ConfigTypeName : WebDavConfig.ConfigTypeName;
        IAdapterConfig account = s3
            ? new S3Config { BucketName = "clipboard", ServiceURL = "http://example.org", ObjectPrefix = "/sync/" }
            : new WebDavConfig { RemoteURL = "http://example.org/sync/", UserName = "user" };
        account.CustomName = "Storage";
        account.RequireEndToEndEncryption = target.RequireEndToEndEncryption;
        fixture.Accounts.SetConfig("1", type, account);
        var settings = fixture.Settings;
        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountType == type);
        fixture.Activate(target, fixture.Config.GetConfig<AccountConfig>());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Setup_ConfigWriteDeniedReportsPermissionFailureWithoutOfferingReset(bool s3)
    {
        using var storage = new StorageStub { DenyConfigWrite = true };
        var target = storage.CreateAdapter(s3, encryptionEnabled: true);
        using var adapter = (IDisposable)target;
        using var fixture = new EncryptionSettingsTests.Fixture();
        SelectStorageAccount(fixture, target, s3);
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        await settings.SubmitEncryptionPasswordAsync("new password", "new password", false);

        Assert.AreEqual(Strings.EncryptionAuthError, settings.EncryptionError);
        Assert.IsFalse(settings.EncryptionSettings.CanResetStorage);
        Assert.IsFalse(storage.Files.ContainsKey(Config));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResetDeniedRequiresRefreshBeforeAnotherAttempt(bool s3)
    {
        using var storage = new StorageStub { DenyConfigWrite = true };
        var initial = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        storage.Files[Config] = initial;
        var target = storage.CreateAdapter(s3, encryptionEnabled: true);
        using var adapter = (IDisposable)target;
        using var fixture = new EncryptionSettingsTests.Fixture();
        SelectStorageAccount(fixture, target, s3);
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        fixture.Dialog.Setup(d => d.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        settings.BeginStorageResetCommand.Execute(null);
        await settings.SubmitEncryptionPasswordAsync("new password", "new password", false);

        Assert.AreEqual(Strings.EncryptionAuthError, settings.EncryptionSettings.Description);
        Assert.IsFalse(settings.EncryptionSettings.CanResetStorage);
        Assert.IsFalse(settings.EncryptionSettings.ShowPassword);
        CollectionAssert.AreEqual(initial, storage.Files[Config]);

        storage.DenyConfigWrite = false;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(settings.EncryptionSettings.CanResetStorage);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearDeniedKeepsTheMismatchAndShowsThePermissionError(bool s3)
    {
        using var storage = new StorageStub { ConditionalDeleteError = HttpStatusCode.Forbidden };
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        var target = storage.CreateAdapter(s3, encryptionEnabled: false);
        using var adapter = (IDisposable)target;
        using var fixture = new EncryptionSettingsTests.Fixture();
        SelectStorageAccount(fixture, target, s3);
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        fixture.Dialog.Setup(d => d.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        await settings.ClearStorageEncryptionCommand.ExecuteAsync(null);

        Assert.IsTrue(settings.ShowStorageMismatch);
        Assert.AreEqual(Strings.EncryptionAuthError, settings.StorageMismatchDescription);
        Assert.IsTrue(storage.Files.ContainsKey(Config));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearStorageCommand_OnlyConfirmationClearsTheMismatchAndRefreshesTheSelectedAccount(bool s3)
    {
        using var storage = new StorageStub();
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        var target = storage.CreateAdapter(s3, encryptionEnabled: false);
        using var adapter = (IDisposable)target;
        using var fixture = new EncryptionSettingsTests.Fixture();
        SelectStorageAccount(fixture, target, s3);
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(settings.ShowStorageMismatch);
        Assert.IsFalse(settings.ShowEncryptionEntry);
        Assert.IsFalse(settings.EncryptionSettings.CanResetStorage);

        var path = (s3 ? "s3://clipboard/sync/" : "http://example.org/sync/") + Config;
        fixture.Dialog.SetupSequence(d => d.ShowConfirmationAsync(It.IsAny<string>(), It.Is<string>(s => s.Contains(path))))
            .ReturnsAsync(false).ReturnsAsync(true);
        await settings.ClearStorageEncryptionCommand.ExecuteAsync(null);
        Assert.AreEqual(0, storage.DeleteAttempts);
        Assert.AreEqual(EncryptionStatus.ModeMismatch, settings.EncryptionSettings.Status);

        await settings.ClearStorageEncryptionCommand.ExecuteAsync(null);
        Assert.AreEqual(1, storage.DeleteAttempts);
        Assert.IsFalse(storage.Files.ContainsKey(Config));
        Assert.IsFalse(settings.ShowStorageMismatch);
        Assert.IsFalse(settings.ShowEncryptionEntry);
        Assert.IsFalse(settings.EncryptionSettings.IsBlocked);
        Assert.AreEqual(EncryptionStatus.Plain, settings.EncryptionSettings.Status);
        Assert.IsFalse(settings.HasEncryptionError);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ResetStorageCommand_RecoversForgottenPasswordOrBrokenConfigAfterConfirmation(bool s3, bool broken)
    {
        const string oldPassword = "old encryption password", newPassword = "new encryption password";
        using var storage = new StorageStub();
        using var other = new Device(storage, s3, encryptionEnabled: true);
        await other.Encryption.RefreshAsync();
        await other.Encryption.UnlockAsync(oldPassword, false);
        var path = Path.Combine(other.Directory.FullName, "old.txt");
        await File.WriteAllTextAsync(path, "old content", Token);
        await other.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token);
        var attachment = storage.Files.Single(f => f.Key.EndsWith(".sc", StringComparison.Ordinal));
        if (broken)
            storage.Files[Config] = "{"u8.ToArray();
        var original = storage.Files[Config];

        var target = storage.CreateAdapter(s3, encryptionEnabled: true);
        using var adapter = (IDisposable)target;
        var keys = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, keys);
        SelectStorageAccount(fixture, target, s3);
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.AreEqual(broken ? EncryptionStatus.Error : EncryptionStatus.Locked, settings.EncryptionSettings.Status);
        Assert.IsTrue(settings.EncryptionSettings.CanResetStorage);
        settings.BeginStorageResetCommand.Execute(null);
        Assert.IsTrue(settings.EncryptionSettings.ConfirmPassword);
        settings.CancelStorageResetCommand.Execute(null);
        Assert.IsFalse(settings.EncryptionSettings.IsResettingStorage);

        fixture.Dialog.SetupSequence(d => d.ShowConfirmationAsync(It.IsAny<string>(), It.Is<string>(s => s.Contains(Config))))
            .ReturnsAsync(false).ReturnsAsync(true);
        settings.BeginStorageResetCommand.Execute(null);
        await settings.SubmitEncryptionPasswordAsync(newPassword, newPassword, true);
        CollectionAssert.AreEqual(original, storage.Files[Config]);
        if (!settings.EncryptionSettings.IsResettingStorage)
            settings.BeginStorageResetCommand.Execute(null);
        await settings.SubmitEncryptionPasswordAsync(newPassword, newPassword, true);
        Assert.IsTrue(settings.EncryptionSettings.IsActive);
        Assert.IsFalse(settings.EncryptionSettings.IsResettingStorage);
        Assert.DoesNotContain(newPassword, Encoding.UTF8.GetString(storage.Files[Config]));
        Assert.IsFalse(storage.Files.ContainsKey(Current));
        CollectionAssert.AreEqual(attachment.Value, storage.Files[attachment.Key]);

        await other.Encryption.RefreshAsync();
        await Assert.ThrowsExactlyAsync<CryptographicException>(() => other.Encryption.UnlockAsync(oldPassword, false));
        await other.Encryption.UnlockAsync(newPassword, false);
        Assert.AreEqual(string.Empty, (await other.Server.GetProfileAsync(Token)).DisplayText);
        await other.Server.SetProfileAsync(new TextProfile("after reset"), cancellationToken: Token);
        Assert.DoesNotContain("after reset", Encoding.UTF8.GetString(storage.Files[Config]));
        using var reopened = new Device(storage, s3, encryptionEnabled: true, keys: keys, config: fixture.Config);
        await reopened.Encryption.RefreshAsync();
        Assert.AreEqual("after reset", (await reopened.Server.GetProfileAsync(Token)).DisplayText);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResetStorage_RequiresTheConfirmedVersionEvenForInvalidSettings(bool s3)
    {
        using var storage = new StorageStub { Version = null };
        var invalid = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode with { Salt = null }));
        storage.Files[Config] = invalid;
        using var device = new Device(storage, s3, encryptionEnabled: true);
        await device.Encryption.RefreshAsync();
        var result = await device.Encryption.ResetStorageEncryptionAsync("new password", false, () =>
            throw new AssertFailedException("Unversioned configuration cannot be reset safely."));
        Assert.AreEqual(EncryptionChangeResult.MissingVersion, result);
        CollectionAssert.AreEqual(invalid, storage.Files[Config]);

        storage.Version = "\"old-version\"";
        var winner = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(Mode));
        storage.BeforeWrite = () =>
        {
            storage.BeforeWrite = null;
            storage.Files[Config] = winner;
            storage.Version = "\"new-version\"";
        };
        result = await device.Encryption.ResetStorageEncryptionAsync("new password", false, () => Task.FromResult(true));
        Assert.AreEqual(EncryptionChangeResult.Changed, result);
        CollectionAssert.AreEqual(winner, storage.Files[Config]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Setup_RecreatingMissingConfigWithoutRememberingRemovesTheOldKey(bool s3)
    {
        using var storage = new StorageStub();
        var keys = new TestKeyStore();
        using var device = new Device(storage, s3, encryptionEnabled: true, keys: keys);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("old password", remember: true);
        Assert.IsTrue(keys.HasKey);

        storage.Files.Remove(Config);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("new password", remember: false);
        Assert.IsFalse(keys.HasKey);
        Assert.IsFalse(device.Encryption.State.Remembered);
        await device.Server.SetProfileAsync(new TextProfile("new clipboard"), cancellationToken: Token);

        var config = new ConfigBase(device.LocalConfig.Path);
        using var reopened = new Device(storage, s3, encryptionEnabled: true, keys: keys, config: config);
        await reopened.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Locked, reopened.Manager.Status);
        Assert.IsFalse(reopened.Encryption.State.HasStoredKey);
        Assert.AreEqual(0, keys.Reads);
        await reopened.Encryption.UnlockAsync("new password", remember: false);
        Assert.AreEqual("new clipboard", (await reopened.Server.GetProfileAsync(Token)).DisplayText);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResetStorage_UnreadableCheckStopsVaultPromptsAndResetRetiresTheOldKey(bool s3)
    {
        using var storage = new StorageStub();
        var keys = new TestKeyStore();
        using var device = new Device(storage, s3, encryptionEnabled: true, keys: keys);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("old password", true);
        var state = JsonSerializer.Deserialize<EncryptedState>(storage.Files[Config], JsonSerializerOptions.Web)!;
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(state.Mode with { Check = "invalid" }));

        await device.Encryption.RefreshAsync();
        await device.Encryption.RefreshAsync();
        Assert.AreEqual(1, keys.Reads);
        Assert.AreEqual(EncryptionStatus.Locked, device.Manager.Status);
        Assert.IsTrue(device.Encryption.State.HasStoredKey);

        var result = await device.Encryption.ResetStorageEncryptionAsync("new password", false, () => Task.FromResult(true));
        Assert.AreEqual(EncryptionChangeResult.Applied, result);
        Assert.IsFalse(device.Encryption.State.HasStoredKey);
        Assert.IsFalse(keys.HasKey);
        await device.Server.SetProfileAsync(new TextProfile("new clipboard"), cancellationToken: Token);
        Assert.AreEqual("new clipboard", (await device.Server.GetProfileAsync(Token)).DisplayText);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeleteState_RequiresOneStrongVersionBeforeSendingAnyDelete(bool s3)
    {
        using var storage = new StorageStub();
        var target = storage.CreateAdapter(s3, encryptionEnabled: true);
        using var adapter = (IDisposable)target;
        await target.InitializeModeAsync(Mode, Token);

        foreach (var invalid in new[] { "", " ", "*", "\"*\"", "unquoted", "W/\"weak\"", "\"one\", \"two\"" })
        {
            Assert.IsFalse(await target.DeleteStateAsync(invalid, Token));
        }
        Assert.AreEqual(0, storage.DeleteAttempts);
        Assert.AreEqual(Mode, await target.ReadModeAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptionOff_UsesLegacyProfileAndRefusesToInitializeEncryption(bool s3)
    {
        using var storage = new StorageStub();
        using var device = new Device(storage, s3, encryptionEnabled: false);
        await device.Encryption.RefreshAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => device.Encryption.UnlockAsync("encryption password", false));

        // Simulate a legacy client publishing to the same directory.
        var legacy = storage.CreateAdapter(s3, encryptionEnabled: false);
        using var adapter = (IDisposable)legacy;
        await legacy.SetProfileAsync(await new TextProfile("legacy text").ToProfileDto(Token), Token);
        Assert.Contains("legacy text", Encoding.UTF8.GetString(storage.Files[Current]));
        Assert.AreEqual("legacy text", (await device.Server.GetProfileAsync(Token)).DisplayText);
        Assert.IsFalse(storage.Files.ContainsKey(Config));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptionOff_EncryptedDirectoryBlocksSyncBeforeAccessingRememberedKey(bool s3)
    {
        using var storage = new StorageStub();
        var keys = new TestKeyStore();
        using var encrypted = new Device(storage, s3, encryptionEnabled: true, keys: keys);
        await encrypted.Encryption.RefreshAsync();
        await encrypted.Encryption.UnlockAsync("encryption password", true);
        var path = Path.Combine(encrypted.Directory.FullName, "private.txt");
        await File.WriteAllTextAsync(path, "private attachment", Token);
        await encrypted.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token);
        var published = storage.Files[Config];
        var names = storage.Files.Keys.ToArray();

        // Reopen the same saved account with the local encryption switch off.
        using var plain = new Device(storage, s3, encryptionEnabled: false, keys: keys, config: encrypted.LocalConfig);
        await plain.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.ModeMismatch, plain.Manager.Status);
        await Assert.ThrowsExactlyAsync<RemoteServerException>(() => plain.Server.GetProfileAsync(Token));
        var blocked = await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => plain.Server.SetProfileAsync(new TextProfile("do not publish"), cancellationToken: Token));
        Assert.IsInstanceOfType<EncryptionSyncException>(blocked.InnerException);
        Assert.AreEqual(0, keys.Reads);
        CollectionAssert.AreEqual(published, storage.Files[Config]);
        CollectionAssert.AreEquivalent(names, storage.Files.Keys.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedStorage_EachInlineOperationReadsOneFreshVersion(bool s3)
    {
        using var storage = new StorageStub();
        using var device = new Device(storage, s3, encryptionEnabled: true);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("encryption password", false);
        var initialReads = storage.ConfigReads;

        await device.Server.SetProfileAsync(new TextProfile("first"), cancellationToken: Token);
        Assert.AreEqual(initialReads + 1, storage.ConfigReads);
        Assert.AreEqual("first", (await device.Server.GetProfileAsync(Token)).DisplayText);
        Assert.AreEqual(initialReads + 2, storage.ConfigReads);

        storage.Version = "\"next-version\"";
        await device.Server.SetProfileAsync(new TextProfile("next"), cancellationToken: Token);
        Assert.AreEqual(initialReads + 3, storage.ConfigReads);
        Assert.AreEqual("next", (await device.Server.GetProfileAsync(Token)).DisplayText);
        Assert.AreEqual(initialReads + 4, storage.ConfigReads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedStorage_ConflictFromRetriedPublishKeepsTheCommittedAttachment(bool s3)
    {
        using var storage = new StorageStub();
        using var device = new Device(storage, s3, encryptionEnabled: true);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("encryption password", false);
        var path = Path.Combine(device.Directory.FullName, "attachment.txt");
        await File.WriteAllTextAsync(path, "published", Token);

        storage.ReportConflictAfterWrite = true;
        await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => device.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token));

        var wire = JsonSerializer.Deserialize<EncryptedState>(storage.Files[Config], JsonSerializerOptions.Web)!.Profile!;
        Assert.IsTrue(storage.Files.ContainsKey("file/" + wire.DataName));
        Assert.AreEqual("attachment.txt", ((FileProfile)await device.Server.GetProfileAsync(Token)).FileName);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedStorage_MissingVersionAllowsReadingButStopsBeforeUploadingAnAttachment(bool s3)
    {
        using var storage = new StorageStub();
        using var device = new Device(storage, s3, encryptionEnabled: true);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("encryption password", false);
        await device.Server.SetProfileAsync(new TextProfile("existing"), cancellationToken: Token);
        storage.Version = null;
        var path = Path.Combine(device.Directory.FullName, "attachment.txt");
        await File.WriteAllTextAsync(path, "private", Token);
        storage.BeforeWrite = () => throw new AssertFailedException("An unversioned clipboard must be read-only.");

        var error = await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => device.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token));
        Assert.AreEqual(Strings.EncryptionStorageUploadNoVersion, error.InnerException?.Message);
        Assert.AreEqual("existing", (await device.Server.GetProfileAsync(Token)).DisplayText);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedStorage_SharesCiphertextAcrossDevicesAndVerifiesDownloads(bool s3)
    {
        using var storage = new StorageStub();
        using var sender = new Device(storage, s3, encryptionEnabled: true);
        using var receiver = new Device(storage, s3, encryptionEnabled: true);
        if (!s3)
        {
            storage.Files.Remove("file/");
            await sender.Adapter.InitializeAsync(Token);
        }
        const string password = "encryption password";
        await sender.Encryption.RefreshAsync();
        await sender.Encryption.UnlockAsync(password, false);
        await sender.Server.SetProfileAsync(new TextProfile("private text"), cancellationToken: Token);
        Assert.DoesNotContain("private text", Encoding.UTF8.GetString(storage.Files[Config]));
        Assert.DoesNotContain(password, Encoding.UTF8.GetString(storage.Files[Config]));
        await Assert.ThrowsExactlyAsync<RemoteServerException>(() => receiver.Server.GetProfileAsync(Token));
        await receiver.Encryption.UnlockAsync(password, false);
        Assert.AreEqual("private text", (await receiver.Server.GetProfileAsync(Token)).DisplayText);

        var name = new string('a', 220) + ".bin";
        var path = Path.Combine(sender.Directory.FullName, name);
        var data = Encoding.UTF8.GetBytes("private content");
        await File.WriteAllBytesAsync(path, data, Token);
        await sender.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token);
        var json = Encoding.UTF8.GetString(storage.Files[Config]);
        Assert.DoesNotContain(name, json);
        var wire = JsonSerializer.Deserialize<EncryptedState>(json, JsonSerializerOptions.Web)!.Profile!;
        Assert.AreEqual(wire.TransferDataHash + ".sc", wire.DataName);
        var stream = storage.Files["file/" + wire.DataName];
        Assert.DoesNotContain("private content", Encoding.UTF8.GetString(stream));
        var received = (FileProfile)await receiver.Server.GetProfileAsync(Token);
        Assert.AreEqual(name, received.FileName);
        stream[^1] ^= 1;
        await Assert.ThrowsExactlyAsync<ProfileDataDownloadException>(
            () => receiver.Server.DownloadProfileDataAsync(received, cancellationToken: Token));
        Assert.IsFalse(File.Exists(received.GetTransferDataSavePath(receiver.Directory.FullName)));
        stream[^1] ^= 1;
        await receiver.Server.DownloadProfileDataAsync(received, cancellationToken: Token);
        CollectionAssert.AreEqual(data, await File.ReadAllBytesAsync(received.FullPath!, Token));

        await sender.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token);
        var next = JsonSerializer.Deserialize<EncryptedState>(storage.Files[Config], JsonSerializerOptions.Web)!.Profile!;
        Assert.AreEqual(wire.Hash, next.Hash);
        Assert.AreNotEqual(wire.DataName, next.DataName);
        Assert.IsFalse(storage.Files.ContainsKey("file/" + wire.DataName));
        Assert.IsTrue(storage.Files.ContainsKey("file/" + next.DataName));
        Assert.IsTrue(storage.Files.ContainsKey(Config));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedStorage_DamagedProfileReadsAsEmptyUntilTheNextEncryptedUpload(bool s3)
    {
        using var storage = new StorageStub();
        using var first = new Device(storage, s3, encryptionEnabled: true);
        const string password = "encryption password";
        await first.Encryption.RefreshAsync();
        await first.Encryption.UnlockAsync(password, false);
        var path = Path.Combine(first.Directory.FullName, "attachment.txt");
        await File.WriteAllTextAsync(path, "old attachment", Token);
        await first.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token);
        var state = JsonSerializer.Deserialize<EncryptedState>(storage.Files[Config], JsonSerializerOptions.Web)!;
        var wire = state.Profile!;
        var attachment = "file/" + wire.DataName;
        var original = storage.Files[attachment];

        // A damaged description can still name an existing attachment. Its name cannot authorize cleanup.
        object[] damagedProfiles =
        [
            new JsonObject(), "invalid", new { Text = (string?)null }, new { Text = "sc1.!" },
            wire with { Hash = new string('0', 64) }, wire with { DataName = "letter.txt" }
        ];
        foreach (var profile in damagedProfiles)
        {
            var damaged = JsonSerializer.SerializeToUtf8Bytes(new { state.Mode, Profile = profile });
            storage.Files[Config] = damaged;
            using var second = new Device(storage, s3, encryptionEnabled: true);
            await Assert.ThrowsExactlyAsync<RemoteServerException>(() => second.Server.GetProfileAsync(Token));
            await second.Encryption.UnlockAsync(password, false);
            var empty = await second.Server.GetProfileAsync(Token);
            Assert.IsInstanceOfType<TextProfile>(empty);
            Assert.AreEqual(string.Empty, empty.DisplayText);
            CollectionAssert.AreEqual(damaged, storage.Files[Config]);

            await second.Server.SetProfileAsync(new TextProfile("replacement text"), cancellationToken: Token);
            Assert.AreEqual("replacement text", (await first.Server.GetProfileAsync(Token)).DisplayText);
            Assert.DoesNotContain("replacement text", Encoding.UTF8.GetString(storage.Files[Config]));
            Assert.IsFalse(storage.Files.ContainsKey(Current));
            CollectionAssert.AreEqual(original, storage.Files[attachment]);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedStorage_ReplacingDamagedProfilePreservesConcurrentPublish(bool s3)
    {
        using var storage = new StorageStub();
        using var device = new Device(storage, s3, encryptionEnabled: true);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("encryption password", false);
        await device.Server.SetProfileAsync(new TextProfile("newer text"), cancellationToken: Token);
        var winner = storage.Files[Config];
        var state = JsonSerializer.Deserialize<EncryptedState>(winner, JsonSerializerOptions.Web)!;
        storage.Files[Config] = JsonSerializer.SerializeToUtf8Bytes(new EncryptedState(state.Mode, new ProfileDto()));
        storage.BeforeWrite = () =>
        {
            storage.BeforeWrite = null;
            storage.Files[Config] = winner;
            storage.Version = "\"new-version\"";
        };

        await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => device.Server.SetProfileAsync(new TextProfile("late text"), cancellationToken: Token));
        CollectionAssert.AreEqual(winner, storage.Files[Config]);
        Assert.AreEqual("newer text", (await device.Server.GetProfileAsync(Token)).DisplayText);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EncryptedStorage_HandlesImageArchiveAndLongTextWithoutOverwritingConcurrentUpdate(bool s3)
    {
        using var storage = new StorageStub();
        using var device = new Device(storage, s3, encryptionEnabled: true);
        await device.Encryption.RefreshAsync();
        await device.Encryption.UnlockAsync("encryption password", false);
        var image = Path.Combine(device.Directory.FullName, "private.png");
        var second = Path.Combine(device.Directory.FullName, "private.pdf");
        await File.WriteAllBytesAsync(image, [1, 2, 3], Token);
        await File.WriteAllBytesAsync(second, [4, 5, 6], Token);
        var text = new string('字', 30_000);
        Profile[] profiles = [new ImageProfile(image), new GroupProfile([image, second]), new TextProfile(text)];
        foreach (var original in profiles)
        {
            await device.Server.SetProfileAsync(original, cancellationToken: Token);
            var downloaded = await device.Server.GetProfileAsync(Token);
            Assert.AreEqual(original.Type, downloaded.Type);
            await device.Server.DownloadProfileDataAsync(downloaded, cancellationToken: Token);
            Assert.IsTrue(await downloaded.IsLocalDataValid(false, Token));
            Assert.AreEqual(await original.GetHash(Token), await downloaded.GetHash(Token));
            if (downloaded is TextProfile longText)
            {
                Assert.AreEqual(text, await longText.ReadFullText(Token));
            }
        }

        var published = storage.Files[Config];
        var attachment = storage.Files.Single(f => f.Key.EndsWith(".sc", StringComparison.Ordinal));
        storage.BeforeWrite = () => storage.Version = "\"new-version\"";
        await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => device.Server.SetProfileAsync(new ImageProfile(image), cancellationToken: Token));
        CollectionAssert.AreEqual(published, storage.Files[Config]);
        CollectionAssert.AreEqual(attachment.Value, storage.Files[attachment.Key]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RequiredEncryption_LostConfigurationDuringUpload_BlocksPublishAndPlaintextFallback(bool s3)
    {
        using var storage = new StorageStub();
        using var sender = new Device(storage, s3, encryptionEnabled: true);
        await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => sender.Server.SetProfileAsync(new TextProfile("private"), cancellationToken: Token));
        await sender.Encryption.UnlockAsync("encryption password", false);

        var path = Path.Combine(sender.Directory.FullName, "private.txt");
        await File.WriteAllTextAsync(path, "private", Token);
        storage.BeforeWrite = () => storage.Files.Remove(Config);
        await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => sender.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token));
        Assert.IsFalse(storage.Files.ContainsKey(Current));
        await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => sender.Server.SetProfileAsync(new TextProfile("private"), cancellationToken: Token));
        Assert.IsFalse(storage.Files.ContainsKey(Current));
    }

    private sealed class TestKeyStore : IDesktopKeyStore
    {
        private byte[]? _key;
        internal bool HasKey => _key != null;
        internal int Reads { get; private set; }

        public Task<byte[]?> ReadAsync(string id)
        {
            Reads++;
            return Task.FromResult(_key?.ToArray());
        }

        public Task SaveAsync(string id, byte[] key)
        {
            _key = key.ToArray();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string id)
        {
            _key = null;
            return Task.CompletedTask;
        }
    }

    private sealed class Device : IDisposable
    {
        internal IEncryptedStorageAdapter Adapter { get; }
        private readonly ServiceProvider _services;
        internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("storage-encryption-");
        internal ConfigBase LocalConfig { get; }
        internal StorageBasedServerHelper Server { get; }
        internal EncryptionManager Manager { get; }
        internal ServerEncryption Encryption => Server.Encryption!;

        internal Device(StorageStub storage, bool s3, bool encryptionEnabled,
            IDesktopKeyStore? keys = null, ConfigBase? config = null)
        {
            Adapter = storage.CreateAdapter(s3, encryptionEnabled);
            LocalConfig = config ?? new ConfigBase(Path.Combine(Directory.FullName, "config.json"));
            var account = new AccountConfig
            {
                AccountType = s3 ? S3Config.ConfigTypeName : WebDavConfig.ConfigTypeName,
                AccountId = "1"
            };
            if (config == null)
            {
                LocalConfig.SetNode(AccountConfig.SavedAccountsConfigKey, new JsonObject
                {
                    [account.AccountType] = new JsonObject
                    {
                        [account.AccountId] = new JsonObject { [AccountKey.Property] = JsonSerializer.SerializeToNode(AccountKey.Create()) }
                    }
                });
            }
            Manager = new EncryptionManager(LocalConfig, keys);
            var environment = new Mock<IProfileEnv>();
            environment.Setup(x => x.GetPersistentDir()).Returns(Directory.FullName);
            _services = new ServiceCollection()
                .AddSingleton(Mock.Of<ILogger>())
                .AddSingleton(Mock.Of<ITrayIcon>())
                .AddSingleton(environment.Object)
                .AddSingleton(Manager)
                .BuildServiceProvider();
            Server = new StorageBasedServerHelper(_services, Adapter);
            Encryption.Activate(account);
        }

        public void Dispose()
        {
            _services.Dispose();
            Manager.Dispose();
            ((IDisposable)Adapter).Dispose();
            Directory.Delete(true);
        }
    }

    private sealed class StorageStub : HttpMessageHandler
    {
        private const string Prefix = "sync/";
        private const string Address = "http://example.org/" + Prefix;
        private const BindingFlags PrivateField = BindingFlags.Instance | BindingFlags.NonPublic;
        internal string? Version { get; set; } = "\"current-version\"";
        internal int DeleteAttempts { get; private set; }
        internal int ConfigReads { get; private set; }
        internal HttpStatusCode? ConditionalDeleteError { get; set; }
        internal bool DenyConfigWrite { get; set; }
        internal Dictionary<string, byte[]> Files { get; } = new() { ["file/"] = [] };
        internal Action? BeforeWrite { get; set; }
        internal bool ReportConflictAfterWrite { get; set; }

        internal IEncryptedStorageAdapter CreateAdapter(bool s3, bool encryptionEnabled)
        {
            return s3 ? CreateS3(encryptionEnabled) : CreateWebDav(encryptionEnabled);
        }

        private WebDavAdapter CreateWebDav(bool encryptionEnabled)
        {
            var adapter = new WebDavAdapter(Mock.Of<ILogger>(), Mock.Of<IAppConfig>());
            var config = new WebDavConfig
            {
                RemoteURL = Address,
                UserName = "user",
                Password = "secret",
                RequireEndToEndEncryption = encryptionEnabled
            };
            adapter.SetConfig(config, new SyncConfig());
            adapter.ApplyConfig();
            var webDav = typeof(WebDavAdapter).GetField("_webDav", PrivateField)!.GetValue(adapter)!;
            var client = new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri(Address) };
            typeof(WebDavBase).GetField("httpClient", PrivateField)!.SetValue(webDav, client);
            return adapter;
        }

        private byte[]? Read(string path)
        {
            if (path == Config)
                ConfigReads++;
            return Files.GetValueOrDefault(path);
        }

        private bool Write(string path, byte[] data, string? ifNoneMatch, string? ifMatch)
        {
            BeforeWrite?.Invoke();
            if (path == Config || ifNoneMatch != null || ifMatch != null)
            {
                if (Files.ContainsKey(path) ? ifMatch != Version : ifNoneMatch != "*")
                {
                    return false;
                }
            }
            Files[path] = data;
            return path != Config || !ReportConflictAfterWrite;
        }

        private HttpStatusCode Delete(string path, string? ifMatch)
        {
            DeleteAttempts++;
            if (ifMatch != null && ConditionalDeleteError is { } status)
                return status;
            if (!Files.ContainsKey(path))
                return HttpStatusCode.NotFound;
            if (ifMatch is not (null or "*") && ifMatch != Version)
                return HttpStatusCode.PreconditionFailed;
            Files.Remove(path);
            return HttpStatusCode.NoContent;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = new Uri(Address).MakeRelativeUri(request.RequestUri!).ToString();
            switch (request.Method.Method)
            {
                case "MKCOL":
                    return new(Files.TryAdd(path.TrimEnd('/') + "/", []) ? HttpStatusCode.Created : HttpStatusCode.MethodNotAllowed);
                case "PUT":
                    if (path == Config && DenyConfigWrite)
                        return new(HttpStatusCode.Forbidden);
                    if (path.Contains('/') && !Files.ContainsKey(path[..(path.LastIndexOf('/') + 1)]))
                        return new(HttpStatusCode.Conflict);
                    var bytes = await request.Content!.ReadAsByteArrayAsync(token);
                    var success = Write(path, bytes, request.Headers.IfNoneMatch.SingleOrDefault()?.ToString(),
                        request.Headers.IfMatch.SingleOrDefault()?.ToString());
                    return new(success ? HttpStatusCode.Created : HttpStatusCode.PreconditionFailed);
                case "GET":
                    if (Read(path) is not { } data)
                    {
                        return new(HttpStatusCode.NotFound);
                    }
                    return new(HttpStatusCode.OK)
                    {
                        Headers = { ETag = Version is null ? null : EntityTagHeaderValue.Parse(Version) },
                        Content = new ByteArrayContent(data)
                    };
                case "DELETE":
                    if (path.EndsWith('/'))
                    {
                        foreach (var key in Files.Keys.Where(key => key.StartsWith(path, StringComparison.Ordinal)).ToArray())
                            Files.Remove(key);
                        return new(HttpStatusCode.NoContent);
                    }
                    return new(Delete(path, request.Headers.IfMatch.SingleOrDefault()?.ToString()));
                default:
                    throw new InvalidOperationException(request.ToString());
            }
        }

        private S3Adapter CreateS3(bool encryptionEnabled)
        {
            var adapter = new S3Adapter(Mock.Of<ILogger>());
            var config = new S3Config
            {
                ServiceURL = "http://example.org",
                BucketName = "clipboard",
                ObjectPrefix = "/" + Prefix,
                AccessKeyId = "id",
                SecretAccessKey = "secret",
                RequireEndToEndEncryption = encryptionEnabled
            };
            adapter.SetConfig(config, new SyncConfig());
            var client = new Mock<AmazonS3Client>(new AnonymousAWSCredentials(), Amazon.RegionEndpoint.USEast1);
            client.Setup(x => x.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((GetObjectRequest request, CancellationToken _) =>
                {
                    if (Read(request.Key[Prefix.Length..]) is not { } data)
                    {
                        throw new AmazonS3Exception("Not found") { StatusCode = HttpStatusCode.NotFound };
                    }
                    return new GetObjectResponse { ResponseStream = new MemoryStream(data), ETag = Version };
                });
            client.Setup(x => x.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
                .Returns(async (PutObjectRequest request, CancellationToken token) =>
                {
                    if (request.Key == Prefix + Config && DenyConfigWrite)
                        throw new AmazonS3Exception("Access denied") { StatusCode = HttpStatusCode.Forbidden };
                    using var stream = new MemoryStream();
                    if (request.InputStream is not null)
                    {
                        await request.InputStream.CopyToAsync(stream, token);
                    }
                    var data = request.ContentBody is null ? stream.ToArray() : Encoding.UTF8.GetBytes(request.ContentBody);
                    if (!Write(request.Key[Prefix.Length..], data, request.IfNoneMatch, request.IfMatch))
                    {
                        throw new AmazonS3Exception("Conflict") { StatusCode = HttpStatusCode.PreconditionFailed };
                    }
                    return new PutObjectResponse();
                });
            client.Setup(x => x.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DeleteObjectRequest request, CancellationToken _) =>
                {
                    Assert.AreEqual("clipboard", request.BucketName);
                    Assert.AreEqual(Prefix + Config, request.Key);
                    var status = Delete(request.Key[Prefix.Length..], request.IfMatch);
                    if (status != HttpStatusCode.NoContent)
                        throw new AmazonS3Exception("Conditional delete failed") { StatusCode = status };
                    return new DeleteObjectResponse { HttpStatusCode = status };
                });
            client.Setup(x => x.DeleteObjectAsync("clipboard", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string key, CancellationToken _) =>
                {
                    return new DeleteObjectResponse { HttpStatusCode = Delete(key[Prefix.Length..], null) };
                });
            var field = typeof(S3Adapter).GetField("_s3Client", PrivateField)!;
            ((AmazonS3Client)field.GetValue(adapter)!).Dispose();
            field.SetValue(adapter, client.Object);
            return adapter;
        }
    }
}
