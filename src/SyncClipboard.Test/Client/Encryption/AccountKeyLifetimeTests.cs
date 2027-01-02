using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;

namespace SyncClipboard.Test.Client.Encryption;

[TestClass]
public sealed class AccountKeyLifetimeTests
{
    private const string Password = "test-only password";
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    [DataRow("damaged")]
    [DataRow("00000000-0000-0000-0000-000000000000")]
    public async Task DamagedLocalReferenceAllowsManualEntryWithoutLosingTheAccountOrTouchingTheVault(string invalidId)
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        var id = store.Entries.Keys.Single();
        var accounts = fixture.Config.GetNode(AccountConfig.SavedAccountsConfigKey)!;
        accounts[account.AccountType]![account.AccountId]!["EncryptionKey"]!["Id"] = invalidId;
        fixture.Config.SetNode(AccountConfig.SavedAccountsConfigKey, accounts);

        using var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path), store);
        var restartedServer = new ServerEncryption(fixture.Remote, restarted);
        restartedServer.Activate(account);
        await restartedServer.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Locked, restarted.Status);
        await restartedServer.UnlockAsync(Password, false);
        Assert.IsNotNull(await restartedServer.GetCipherAsync(Token));
        Assert.IsEmpty(store.Reads);
        fixture.Dialog.Setup(d => d.ShowConfirmationAsync(Strings.ConfirmDelete, It.IsAny<string>())).ReturnsAsync(true);
        await fixture.Settings.RemoveAccountCommand.ExecuteAsync(null);

        Assert.IsNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
        Assert.AreEqual(id, store.Entries.Keys.Single());
        Assert.IsEmpty(store.Deletes);
    }

    [TestMethod]
    public async Task IndependentInstallationsWithTheSameAccountIdUseDistinctVaultUuids()
    {
        var store = new TestKeyStore();
        using var first = new EncryptionSettingsTests.Fixture(null, store);
        using var second = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(first);
        var firstId = store.Entries.Keys.Single();
        second.Remote.Mode = first.Remote.Mode;
        var other = await RememberAsync(second);

        Assert.AreEqual(account.AccountId, other.AccountId);
        Assert.HasCount(2, store.Entries);
        foreach (var id in store.Entries.Keys)
            Assert.IsTrue(Guid.TryParseExact(id, "D", out _));

        Assert.IsTrue(await first.Accounts.RemoveConfigAsync(account.AccountType, account.AccountId));
        Assert.AreEqual(firstId, store.Deletes.Single());
        Assert.AreNotEqual(firstId, store.Entries.Keys.Single());
        using var restarted = new EncryptionManager(new ConfigBase(second.Config.Path), store);
        var restartedServer = new ServerEncryption(second.Remote, restarted);
        restartedServer.Activate(other);
        Assert.IsNotNull(await restartedServer.GetCipherAsync(Token));
    }

    [TestMethod]
    public async Task DisablingLocalEncryptionBlocksAnEncryptedServerWithoutUsingTheRememberedKey()
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        var config = (OfficialConfig)fixture.Accounts.GetConfig(account.AccountType, account.AccountId)!;
        fixture.Accounts.SetConfig(account.AccountId, account.AccountType, config with { RequireEndToEndEncryption = false });
        fixture.Activate(fixture.Remote, account);
        await fixture.Server.RefreshAsync();

        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => fixture.Server.GetCipherAsync(Token));
        Assert.IsEmpty(store.Reads);
        Assert.IsEmpty(store.Deletes);

        fixture.Accounts.SetConfig(account.AccountId, account.AccountType, config);
        fixture.Activate(fixture.Remote, account);
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
        Assert.HasCount(1, store.Reads);
    }

    [TestMethod]
    public async Task RenamingTheLoginRestoresTheSameKeyWhenTheServerCheckStillMatches()
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        var id = store.Entries.Keys.Single();
        var config = (OfficialConfig)fixture.Accounts.GetConfig(account.AccountType, account.AccountId)!;
        fixture.Accounts.SetConfig(account.AccountId, account.AccountType, config with { UserName = "renamed" });

        using var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path), store);
        var restartedServer = new ServerEncryption(fixture.Remote, restarted);
        restartedServer.Activate(account);
        Assert.IsNotNull(await restartedServer.GetCipherAsync(Token));
        Assert.AreEqual(id, store.Reads.Single());
        Assert.IsEmpty(store.Deletes);
    }

    [TestMethod]
    public async Task FailedKeyDeletionKeepsTheSelectedAccountAndNetworkRulesUntilRetrySucceeds()
    {
        var store = new TestKeyStore { DenyDelete = true };
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        var id = store.Entries.Keys.Single();
        var other = account with { AccountId = "2" };
        var rules = new NetworkAccountSwitchConfig
        {
            Enabled = true,
            DefaultAccount = account,
            NoMatchAction = NetworkNoMatchAction.SwitchToDefaultAccount,
            Rules =
            [
                new() { TargetAccount = account, WifiSsids = ["Home"] },
                new() { TargetAccount = other, WifiSsids = ["Office"] }
            ]
        };
        fixture.Config.SetConfig(rules);
        ChooseDeletion(fixture, deleteKey: true);

        await fixture.Settings.RemoveAccountCommand.ExecuteAsync(null);

        fixture.Dialog.Verify(d => d.ShowMessageAsync(
            It.IsAny<string>(), It.Is<string>(s => !string.IsNullOrWhiteSpace(s))), Times.Once);
        Assert.AreEqual(id, store.Deletes.Single());
        Assert.IsNotNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
        Assert.AreEqual(account.AccountId, fixture.Settings.SelectedAccount?.AccountId);
        Assert.AreEqual(account, fixture.Config.GetConfig<AccountConfig>());
        Assert.AreEqual(rules, fixture.Config.GetConfig<NetworkAccountSwitchConfig>());

        store.DenyDelete = false;
        await fixture.Settings.RemoveAccountCommand.ExecuteAsync(null);

        Assert.HasCount(2, store.Deletes);
        Assert.AreEqual(id, store.Deletes.Last());
        Assert.IsEmpty(store.Entries);
        Assert.IsNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
        Assert.IsFalse(fixture.Settings.HasSelectedAccount);
        var cleaned = fixture.Config.GetConfig<NetworkAccountSwitchConfig>();
        Assert.IsTrue(cleaned.DefaultAccount.IsEmpty());
        Assert.AreEqual(other, cleaned.Rules.Single().TargetAccount);
    }

    [TestMethod]
    public async Task AccountOnlySkipsTheVaultAndRemovesRulesAfterConfirmation()
    {
        var store = new TestKeyStore { DenyDelete = true };
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        var id = store.Entries.Keys.Single();
        var rules = new NetworkAccountSwitchConfig
        {
            DefaultAccount = account,
            Rules = [new() { TargetAccount = account, WifiSsids = ["Home"] }]
        };
        fixture.Config.SetConfig(rules);

        ChooseDeletion(fixture, deleteKey: null);
        await fixture.Settings.RemoveAccountCommand.ExecuteAsync(null);
        Assert.IsNotNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
        Assert.AreEqual(rules, fixture.Config.GetConfig<NetworkAccountSwitchConfig>());

        ChooseDeletion(fixture, deleteKey: false);
        await fixture.Settings.RemoveAccountCommand.ExecuteAsync(null);
        Assert.IsNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
        Assert.IsTrue(fixture.Config.GetConfig<AccountConfig>().IsEmpty());
        var cleaned = fixture.Config.GetConfig<NetworkAccountSwitchConfig>();
        Assert.IsTrue(cleaned.DefaultAccount.IsEmpty());
        Assert.IsEmpty(cleaned.Rules);
        Assert.IsEmpty(store.Deletes);
        Assert.AreEqual(id, store.Entries.Keys.Single());
    }

    [TestMethod]
    public async Task AccountWithoutSavedKeyUsesOrdinaryConfirmation()
    {
        using var fixture = new EncryptionSettingsTests.Fixture();
        var account = fixture.Config.GetConfig<AccountConfig>();
        fixture.Dialog.Setup(d => d.ShowConfirmationAsync(Strings.ConfirmDelete, It.IsAny<string>())).ReturnsAsync(true);
        await fixture.Settings.RemoveAccountCommand.ExecuteAsync(null);
        Assert.IsNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
    }

    private static void ChooseDeletion(EncryptionSettingsTests.Fixture fixture, bool? deleteKey) =>
        fixture.Dialog.Setup(d => d.ShowThreeButtonConfirmationAsync(
            Strings.ConfirmDelete, It.Is<string>(s => s.Contains(Strings.DeleteAccountKeyChoice)),
            Strings.DeleteAccountWithKey, Strings.DeleteAccountOnly, Strings.Cancel)).ReturnsAsync(deleteKey);

    [TestMethod]
    public async Task DecliningReadAloneLeavesTheKeyAvailableForAccountRemoval()
    {
        var store = new TestKeyStore { DenyRead = true };
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        var id = store.Entries.Keys.Single();
        fixture.Manager.Disconnect();
        fixture.Activate(fixture.Remote, account);
        await fixture.Server.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Locked, fixture.Manager.Status);
        store.DenyRead = false;
        using var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path), store);
        var restartedServer = new ServerEncryption(fixture.Remote, restarted);
        restartedServer.Activate(account);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => restartedServer.GetCipherAsync(Token));
        Assert.AreEqual(id, store.Reads.Single());
        Assert.IsEmpty(store.Deletes);

        Assert.IsTrue(await fixture.Accounts.RemoveConfigAsync(account.AccountType, account.AccountId));
        Assert.AreEqual(id, store.Deletes.Single());
        Assert.IsEmpty(store.Entries);
    }

    [TestMethod]
    public async Task ManualUnlockWithoutRememberingReportsFailedRemovalAndAllowsRetry()
    {
        var store = new TestKeyStore { DenyRead = true, DenyDelete = true };
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        fixture.Manager.Disconnect();
        fixture.Activate(fixture.Remote, account);
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        await settings.SubmitEncryptionPasswordAsync(Password, "", remember: false);

        Assert.AreEqual(Strings.EncryptionKeyCleanupFailed, settings.EncryptionError);
        Assert.AreEqual(Strings.EncryptionUnlocked, settings.EncryptionSettings.KeyDescription);
        Assert.IsTrue(settings.EncryptionSettings.CanForget);
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
        Assert.HasCount(1, store.Entries);

        store.DenyDelete = false;
        fixture.Dialog.Setup(d => d.ShowConfirmationAsync(Strings.EncryptionForget, It.IsAny<string>())).ReturnsAsync(true);
        await settings.ForgetEncryptionKeyCommand.ExecuteAsync(null);
        Assert.IsEmpty(store.Entries);
        Assert.IsFalse(settings.EncryptionSettings.HasStoredKey);
    }

    [TestMethod]
    public async Task UnsupportedVaultStillAllowsThisSessionAndDoesNotRequireDeletingANonexistentKey()
    {
        var store = new TestKeyStore { Unavailable = true };
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var settings = fixture.Settings;
        var account = fixture.Config.GetConfig<AccountConfig>();
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        await settings.SubmitEncryptionPasswordAsync(Password, Password, remember: true);

        Assert.AreEqual(EncryptionKeyStoreText.RememberFailed, settings.EncryptionError);
        Assert.IsTrue(settings.ShowEncryptionDetails);
        Assert.AreEqual(Strings.EncryptionUnlocked, settings.EncryptionSettings.KeyDescription);
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
        Assert.IsFalse(fixture.Manager.State.HasStoredKey);
        Assert.IsTrue(await fixture.Accounts.RemoveConfigAsync(account.AccountType, account.AccountId));
        Assert.IsEmpty(store.Deletes);
    }

    [TestMethod]
    public async Task FailedForgetRetainsTheEntryAndAllowsAnotherAttempt()
    {
        var store = new TestKeyStore { DenyDelete = true };
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        fixture.Dialog.Setup(d => d.ShowConfirmationAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        await settings.ForgetEncryptionKeyCommand.ExecuteAsync(null);

        Assert.AreEqual(Strings.EncryptionForgetFailed, settings.EncryptionError);
        Assert.IsTrue(settings.EncryptionSettings.CanForget);
        Assert.IsTrue(fixture.Manager.State.Remembered);
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
        using (var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path), store))
        {
            var restartedServer = new ServerEncryption(fixture.Remote, restarted);
            restartedServer.Activate(account);
            Assert.IsNotNull(await restartedServer.GetCipherAsync(Token));
        }

        store.DenyDelete = false;
        await settings.ForgetEncryptionKeyCommand.ExecuteAsync(null);
        Assert.IsEmpty(store.Entries);
        Assert.IsTrue(settings.EncryptionSettings.ShowPassword);
        Assert.IsFalse(fixture.Manager.State.HasStoredKey);
        Assert.IsNotNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FirstSuccessfulRefreshAfterNetworkFailureCompletesTheKeyPrompt(bool deny)
    {
        var store = new TestKeyStore { DenyRead = deny };
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await RememberAsync(fixture);
        using var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path), store);
        var restartedServer = new ServerEncryption(fixture.Remote, restarted);
        restartedServer.Activate(account);
        fixture.Remote.Failure = new HttpRequestException();
        await restartedServer.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Error, restarted.Status);
        fixture.Remote.Failure = null;
        await restartedServer.RefreshAsync();
        Assert.AreEqual(deny ? EncryptionStatus.Locked : EncryptionStatus.Unlocked, restarted.Status);
        Assert.HasCount(1, store.Reads);
    }

    private static async Task<AccountConfig> RememberAsync(EncryptionSettingsTests.Fixture fixture)
    {
        var account = fixture.Config.GetConfig<AccountConfig>();
        fixture.Activate(fixture.Remote, account);
        await fixture.Server.RefreshAsync();
        await fixture.Server.UnlockAsync(Password, remember: true);
        return account;
    }

    private sealed class TestKeyStore : IDesktopKeyStore
    {
        public Dictionary<string, byte[]> Entries { get; } = [];
        public List<string> Reads { get; } = [];
        public List<string> Deletes { get; } = [];
        public bool Unavailable { get; set; }
        public bool DenyRead { get; set; }
        public bool DenyDelete { get; set; }

        public Task<byte[]?> ReadAsync(string id)
        {
            Reads.Add(id);
            return Task.FromResult(!DenyRead && Entries.TryGetValue(id, out var key) ? key.ToArray() : null);
        }

        public Task SaveAsync(string id, byte[] key)
        {
            if (Unavailable)
                return Task.FromException(new PlatformNotSupportedException());
            Entries[id] = key.ToArray();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string id)
        {
            Deletes.Add(id);
            if (DenyDelete)
                return Task.FromException(new IOException("Key deletion denied."));
            Entries.Remove(id);
            return Task.CompletedTask;
        }
    }
}
