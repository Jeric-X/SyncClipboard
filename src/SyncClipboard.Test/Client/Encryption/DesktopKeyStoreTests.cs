using SyncClipboard.Core.Commons;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using System.Security.Cryptography;

namespace SyncClipboard.Test.Client.Encryption;

[TestClass]
public class DesktopKeyStoreTests
{
    [TestMethod]
    [DataRow("00ce55fc-8603-4521-9703-966f2ec79../")]
    [DataRow("00CE55FC-8603-4521-9703-966F2EC7928D")]
    [DataRow("00ce55fc860345219703966f2ec7928d")]
    [DataRow("00000000-0000-0000-0000-000000000000")]
    public async Task InvalidIdsCannotSelectAnArbitraryFileOrVaultEntry(string id)
    {
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => DesktopKeyStore.Instance.ReadAsync(id));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => DesktopKeyStore.Instance.SaveAsync(id, new byte[32]));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => DesktopKeyStore.Instance.DeleteAsync(id));
    }

    [TestMethod]
    public async Task InvalidKeyIsRejectedBeforeOpeningVault()
    {
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => DesktopKeyStore.Instance.SaveAsync(NewId(), new byte[31]));
        Assert.AreEqual("key", error.ParamName);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task DeviceVaultReplacesAndForgetsOnlyTheRequestedKey()
    {
        RequireVault();
        string first = NewId();
        string second = NewId();
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] replacement = RandomNumberGenerator.GetBytes(32);
        try
        {
            Assert.IsNull(await DesktopKeyStore.Instance.ReadAsync(first));
            await DesktopKeyStore.Instance.SaveAsync(first, key);
            await DesktopKeyStore.Instance.SaveAsync(second, key);
            await DesktopKeyStore.Instance.SaveAsync(first, replacement);
            CollectionAssert.AreEqual(replacement, await DesktopKeyStore.Instance.ReadAsync(first));
            CollectionAssert.AreEqual(key, await DesktopKeyStore.Instance.ReadAsync(second));
            await DesktopKeyStore.Instance.DeleteAsync(first);
            Assert.IsNull(await DesktopKeyStore.Instance.ReadAsync(first));
            CollectionAssert.AreEqual(key, await DesktopKeyStore.Instance.ReadAsync(second));
        }
        finally
        {
            await Task.WhenAll(DesktopKeyStore.Instance.DeleteAsync(first), DesktopKeyStore.Instance.DeleteAsync(second));
        }
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task RememberedKeyUnlocksAfterRestartUntilForgotten()
    {
        RequireVault();
        using var fixture = new EncryptionSettingsTests.Fixture();
        string password = NewId();
        var first = fixture.Config.GetConfig<AccountConfig>();
        var second = first with { AccountId = "2" };
        fixture.Activate(fixture.Remote, first);
        try
        {
            await fixture.Settings.RefreshEncryptionCommand.ExecuteAsync(null);
            await fixture.Settings.SubmitEncryptionPasswordAsync(password, password, true);
            Assert.IsFalse(File.ReadAllText(fixture.Config.Path).Contains(password, StringComparison.Ordinal));
            Assert.IsTrue(fixture.Manager.State.Remembered);

            using var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path));
            var restartedServer = new ServerEncryption(fixture.Remote, restarted);
            restartedServer.Activate(second);
            await restartedServer.RefreshAsync();
            Assert.AreEqual(EncryptionStatus.Locked, restarted.Status);
            restartedServer.Activate(first);
            await restartedServer.RefreshAsync();
            Assert.AreEqual(EncryptionStatus.Unlocked, restarted.Status);
            Assert.IsTrue(restarted.State.Remembered);
            await restarted.LockAsync();
            Assert.IsFalse(restarted.State.Remembered);

            using var afterForget = new EncryptionManager(new ConfigBase(fixture.Config.Path));
            var afterForgetServer = new ServerEncryption(fixture.Remote, afterForget);
            afterForgetServer.Activate(first);
            await afterForgetServer.RefreshAsync();
            Assert.AreEqual(EncryptionStatus.Locked, afterForget.Status);
        }
        finally
        {
            await fixture.Accounts.RemoveConfigAsync(first.AccountType, first.AccountId);
        }
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResetInvalidatesTheRememberedKeyEvenWhenAnotherDeviceHasAlreadySetUp(bool initializedElsewhere)
    {
        RequireVault();
        using var fixture = new EncryptionSettingsTests.Fixture();
        var account = fixture.Config.GetConfig<AccountConfig>();
        fixture.Activate(fixture.Remote, account);
        try
        {
            await fixture.Server.RefreshAsync();
            await fixture.Server.UnlockAsync(NewId(), true);
            Assert.IsTrue(fixture.Manager.State.Remembered);
            var oldMode = fixture.Remote.Mode;
            fixture.Remote.Mode = new(Enabled: true);
            if (initializedElsewhere)
            {
                using var other = new EncryptionSettingsTests.Fixture();
                await other.Server.RefreshAsync();
                await other.Server.UnlockAsync(NewId(), false);
                fixture.Remote.Mode = other.Remote.Mode;
            }

            await fixture.Server.RefreshAsync();
            Assert.AreEqual(initializedElsewhere ? EncryptionStatus.Locked : EncryptionStatus.Setup, fixture.Manager.Status);
            Assert.IsFalse(fixture.Manager.State.Remembered);
            // Restoring a backup of the old server must not unlock it automatically.
            fixture.Remote.Mode = oldMode;
            using var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path));
            var restartedServer = new ServerEncryption(fixture.Remote, restarted);
            restartedServer.Activate(account);
            await restartedServer.RefreshAsync();
            Assert.AreEqual(EncryptionStatus.Locked, restarted.Status);
        }
        finally
        {
            await fixture.Accounts.RemoveConfigAsync(account.AccountType, account.AccountId);
        }
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task RecreatingASavedAccountDoesNotInheritItsRememberedKey()
    {
        RequireVault();
        using var fixture = new EncryptionSettingsTests.Fixture();
        var account = fixture.Config.GetConfig<AccountConfig>();
        fixture.Activate(fixture.Remote, account);
        try
        {
            await fixture.Server.RefreshAsync();
            await fixture.Server.UnlockAsync(NewId(), true);
            fixture.Manager.Disconnect();
            Assert.IsTrue(await fixture.Accounts.RemoveConfigAsync(account.AccountType, account.AccountId));
            var config = new OfficialConfig { RequireEndToEndEncryption = true };
            fixture.Accounts.SetConfig(account.AccountId, account.AccountType, config);
            fixture.Accounts.SelectAccount(account, AccountManager.AccountSelectionOrigin.Manual);
            using var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path));
            var restartedServer = new ServerEncryption(fixture.Remote, restarted);
            restartedServer.Activate(account);
            await restartedServer.RefreshAsync();
            Assert.AreEqual(EncryptionStatus.Locked, restarted.Status);
        }
        finally
        {
            await fixture.Accounts.RemoveConfigAsync(account.AccountType, account.AccountId);
        }
    }

    private static void RequireVault()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            Assert.Inconclusive("No supported desktop vault.");
        if (!OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SYNCCLIPBOARD_TEST_VAULT") != "1")
            Assert.Inconclusive("Set SYNCCLIPBOARD_TEST_VAULT=1 to test a local desktop keyring.");
    }

    private static string NewId() => Guid.NewGuid().ToString("D");
}
