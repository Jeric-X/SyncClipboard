using SyncClipboard.Core.Commons;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;

namespace SyncClipboard.Test.Client.Encryption;

[TestClass]
public sealed class KeychainAccessTests
{
    private const string Password = "test-only password";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DecliningAccessRequiresManualUnlockUntilUserChoosesToRememberAgain(bool remember)
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await PrepareRememberedAccountAsync(fixture, store);
        var settings = fixture.Settings;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.PropertyChanged += (_, _) =>
        {
            if (settings.EncryptionSettings.Status == EncryptionStatus.WaitingForKeychain)
                waiting.TrySetResult();
        };

        var refresh = settings.RefreshEncryptionCommand.ExecuteAsync(null);
        await waiting.Task.WaitAsync(Timeout, Token);
        Assert.IsTrue(settings.ShowEncryptionEntry);
        Assert.AreEqual(EncryptionKeyStoreText.Waiting, settings.EncryptionSettings.EntryStatus);
        Assert.AreEqual(EncryptionKeyStoreText.Waiting, settings.EncryptionSettings.Heading);
        Assert.AreEqual(EncryptionKeyStoreText.Hint, settings.EncryptionSettings.Description);
        Assert.IsFalse(settings.EncryptionSettings.ShowPassword);
        Assert.IsFalse(settings.CanRefreshEncryption);
        Assert.IsFalse(settings.ShowEncryptionProgress);

        var background = fixture.Server.RefreshAsync();
        var sync = fixture.Server.GetCipherAsync(Token);
        Assert.IsFalse(sync.IsCompleted);
        Assert.AreEqual(1, store.Reads);
        store.FirstRequest.SetResult(false);
        await Task.WhenAll(refresh, background).WaitAsync(Timeout, Token);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => sync.WaitAsync(Timeout, Token));
        Assert.IsTrue(settings.EncryptionSettings.ShowPassword);
        Assert.IsFalse(settings.EncryptionSettings.ConfirmPassword);
        Assert.IsTrue(settings.IsEncryptionIdle);

        // Restarting immediately after declining must not reopen the prompt, even before manual unlock.
        using (var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path), store))
        {
            var restartedServer = new ServerEncryption(fixture.Remote, restarted);
            restartedServer.Activate(account);
            await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => restartedServer.GetCipherAsync(Token));
        }
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        await settings.SubmitEncryptionPasswordAsync("wrong password", "", remember);
        Assert.AreEqual(Strings.EncryptionInvalidPassword, settings.EncryptionError);
        Assert.AreEqual(1, store.Saves);
        Assert.AreEqual(0, store.Deletes);
        Assert.IsTrue(store.HasSavedKey);
        await settings.SubmitEncryptionPasswordAsync(Password, "", remember);
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
        Assert.AreEqual(1, store.Reads);
        Assert.AreEqual(remember, store.HasSavedKey);
        Assert.AreEqual(remember ? EncryptionKeyStoreText.Remembered : Strings.EncryptionUnlocked,
            settings.EncryptionSettings.KeyDescription);
        Assert.AreEqual(remember ? 2 : 1, store.Saves);

        using var next = new EncryptionManager(new ConfigBase(fixture.Config.Path), store);
        var nextServer = new ServerEncryption(fixture.Remote, next);
        nextServer.Activate(account);
        if (remember)
            Assert.IsNotNull(await nextServer.GetCipherAsync(Token));
        else
            await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => nextServer.GetCipherAsync(Token));
        Assert.AreEqual(remember, next.State.HasStoredKey);
        Assert.AreEqual(remember ? 2 : 1, store.Reads);
    }

    [TestMethod]
    public async Task RefusalSuppressesFurtherPromptsEvenWhenThePreferenceCannotBeSaved()
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await PrepareRememberedAccountAsync(fixture, store);
        using var manager = new EncryptionManager(new ReadOnlyConfig(fixture.Config.Path), store);
        var server = new ServerEncryption(fixture.Remote, manager);
        server.Activate(account);
        store.FirstRequest.SetResult(false);
        await server.RefreshAsync();
        server.Deactivate();
        server = new ServerEncryption(fixture.Remote, manager);
        server.Activate(account);
        await server.RefreshAsync();

        Assert.AreEqual(EncryptionStatus.Locked, manager.Status);
        Assert.AreEqual(1, store.Reads);
        Assert.IsTrue(manager.State.HasStoredKey);
        // Removing the old key succeeds, but the read-only account cannot record the change.
        var error = await Assert.ThrowsExactlyAsync<LocalKeyException>(() => server.UnlockAsync(Password, remember: false));
        Assert.IsInstanceOfType<IOException>(error.InnerException);
        Assert.IsFalse(store.HasSavedKey);
        Assert.IsNotNull(await server.GetCipherAsync(Token));
    }

    private sealed class ReadOnlyConfig(string path) : ConfigBase(path)
    {
        protected override bool Save()
        {
            Load();
            return false;
        }
    }

    [TestMethod]
    public async Task AccountRemovalWaitsForTheOutstandingSaveAndCleansUpItsEntry()
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = fixture.Config.GetConfig<AccountConfig>();
        await fixture.Server.RefreshAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeWrite = () =>
        {
            started.TrySetResult();
            return release.Task;
        };
        var save = fixture.Server.UnlockAsync(Password, remember: true);
        Task<bool> removal;
        try
        {
            await started.Task.WaitAsync(Timeout, Token);
            removal = fixture.Accounts.RemoveConfigAsync(account.AccountType, account.AccountId);
            Assert.IsFalse(removal.IsCompleted);
            Assert.IsNotNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
        }
        finally
        {
            release.TrySetResult();
        }
        await save.WaitAsync(Timeout, Token);
        Assert.IsTrue(await removal.WaitAsync(Timeout, Token));
        Assert.IsFalse(store.HasSavedKey);
        Assert.IsNull(fixture.Accounts.GetConfig(account.AccountType, account.AccountId));
    }

    [TestMethod]
    public async Task ReconnectingTheSameAccountReusesTheInMemoryKeyUntilTheServerResets()
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        await fixture.Server.RefreshAsync();
        await fixture.Server.UnlockAsync(Password, remember: false);

        var replacement = new EncryptionSettingsTests.Target(fixture.Config, fixture.Accounts) { Mode = fixture.Remote.Mode };
        fixture.Activate(replacement, fixture.Config.GetConfig<AccountConfig>());
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
        Assert.AreEqual(0, store.Reads);

        replacement.Mode = new(Enabled: true);
        await fixture.Server.RefreshAsync();
        Assert.IsTrue(fixture.Settings.EncryptionSettings.ConfirmPassword);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => fixture.Server.GetCipherAsync(Token));
    }

    [TestMethod]
    public async Task ReconnectingTheSameAccountUsesTheAuthorizationAlreadyInProgress()
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await PrepareRememberedAccountAsync(fixture, store);
        var original = fixture.Server.RefreshAsync();
        var replacement = new EncryptionSettingsTests.Target(fixture.Config, fixture.Accounts)
        {
            Mode = fixture.Remote.Mode
        };
        fixture.Activate(replacement, account);
        var reconnect = fixture.Server.RefreshAsync();
        store.FirstRequest.SetResult(true);
        await Task.WhenAll(original, reconnect).WaitAsync(Timeout, Token);
        Assert.IsTrue(fixture.Settings.EncryptionSettings.IsActive);
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
        Assert.AreEqual(1, store.Reads);
    }

    [TestMethod]
    public async Task SwitchingAccountsWhileWaitingDoesNotBlockOrUnlockTheOtherAccount()
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await PrepareRememberedAccountAsync(fixture, store);
        var manager = fixture.Manager;
        var pending = fixture.Server.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.WaitingForKeychain, manager.Status);

        fixture.Activate(fixture.Remote, account with { AccountId = "2" });
        await fixture.Server.RefreshAsync().WaitAsync(Timeout, Token);
        Assert.AreEqual(EncryptionStatus.Locked, manager.Status);
        store.FirstRequest.SetResult(true);
        await pending.WaitAsync(Timeout, Token);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => fixture.Server.GetCipherAsync(Token));
        Assert.AreEqual(1, store.Reads);

        fixture.Activate(fixture.Remote, account);
        Assert.IsNotNull(await fixture.Server.GetCipherAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PendingSaveOrDeleteDoesNotBlockAnotherAccountOrAskForAccessAgain(bool deleting)
    {
        var store = new TestKeyStore();
        store.FirstRequest.SetResult(true);
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = fixture.Config.GetConfig<AccountConfig>();
        var manager = fixture.Manager;
        fixture.Activate(fixture.Remote, account);
        await fixture.Server.RefreshAsync();
        if (deleting)
            await fixture.Server.UnlockAsync(Password, remember: true);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeWrite = () =>
        {
            started.TrySetResult();
            return release.Task;
        };
        var pending = deleting ? manager.LockAsync() : fixture.Server.UnlockAsync(Password, remember: true);
        Task sameAccount;
        try
        {
            await started.Task.WaitAsync(Timeout, Token);
            Assert.AreEqual(EncryptionStatus.WaitingForKeychain, manager.Status);
            sameAccount = fixture.Server.RefreshAsync();
            Assert.AreEqual(EncryptionStatus.WaitingForKeychain, manager.Status);

            var other = new EncryptionSettingsTests.Target(fixture.Config, fixture.Accounts) { Mode = fixture.Remote.Mode };
            fixture.Activate(other, account with { AccountId = "2" });
            await fixture.Server.RefreshAsync().WaitAsync(Timeout, Token);
            Assert.AreEqual(EncryptionStatus.Locked, manager.Status);
        }
        finally
        {
            release.TrySetResult();
        }
        try
        {
            await Task.WhenAll(pending, sameAccount).WaitAsync(Timeout, Token);
        }
        catch (OperationCanceledException) when (!Token.IsCancellationRequested)
        {
            // The old account's action may be cancelled on switch.
        }
        Assert.AreEqual(EncryptionStatus.Locked, manager.Status);
        Assert.AreEqual(0, store.Reads);
        Assert.AreEqual(1, store.Saves);
        // A save that finished after the switch must remove its unreferenced key.
        Assert.IsFalse(store.HasSavedKey);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResetDuringReadWaitsForThePromptAndOnlyRestoresTheNewKey(bool grantOldRead)
    {
        var store = new TestKeyStore();
        using var fixture = new EncryptionSettingsTests.Fixture(null, store);
        var account = await PrepareRememberedAccountAsync(fixture, store);
        var manager = fixture.Manager;
        var oldMode = fixture.Remote.Mode;
        var pending = fixture.Server.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.WaitingForKeychain, manager.Status);

        fixture.Remote.Mode = new(Enabled: true);
        var reset = fixture.Server.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.WaitingForKeychain, manager.Status);
        store.FirstRequest.SetResult(grantOldRead);
        await Task.WhenAll(pending, reset).WaitAsync(Timeout, Token);
        Assert.AreEqual(EncryptionStatus.Setup, manager.Status);

        // Even a restored server backup must no longer unlock with the obsolete credential.
        fixture.Remote.Mode = oldMode;
        using (var restarted = new EncryptionManager(new ConfigBase(fixture.Config.Path), store))
        {
            var restartedServer = new ServerEncryption(fixture.Remote, restarted);
            restartedServer.Activate(account);
            await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => restartedServer.GetCipherAsync(Token));
        }
        Assert.AreEqual(1, store.Reads);
        Assert.AreEqual(0, store.Deletes);

        fixture.Remote.Mode = new(Enabled: true);
        await fixture.Server.UnlockAsync("new test-only password", remember: true);
        using var next = new EncryptionManager(new ConfigBase(fixture.Config.Path), store);
        var nextServer = new ServerEncryption(fixture.Remote, next);
        nextServer.Activate(account);
        Assert.IsNotNull(await nextServer.GetCipherAsync(Token));
        Assert.AreEqual(2, store.Reads);
        Assert.AreEqual(2, store.Saves);
        Assert.AreEqual(0, store.Deletes);
    }

    private static async Task<AccountConfig> PrepareRememberedAccountAsync(
        EncryptionSettingsTests.Fixture fixture, TestKeyStore store)
    {
        var account = fixture.Config.GetConfig<AccountConfig>();
        using var previous = new EncryptionManager(fixture.Config, store);
        var previousServer = new ServerEncryption(fixture.Remote, previous);
        previousServer.Activate(account);
        await previousServer.RefreshAsync();
        await previousServer.UnlockAsync(Password, remember: true);
        fixture.Activate(fixture.Remote, account);
        return account;
    }

    private sealed class TestKeyStore : IDesktopKeyStore
    {
        private string? _id;
        private byte[]? _key;
        public int Reads, Saves, Deletes;
        public bool HasSavedKey => _key != null;
        public TaskCompletionSource<bool> FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<Task>? BeforeWrite { get; set; }

        public async Task<byte[]?> ReadAsync(string id)
        {
            if (Interlocked.Increment(ref Reads) == 1 && !await FirstRequest.Task)
                return null;
            return id == _id ? _key?.ToArray() : null;
        }

        public async Task SaveAsync(string id, byte[] key)
        {
            Interlocked.Increment(ref Saves);
            if (BeforeWrite != null)
                await BeforeWrite();
            _id = id;
            _key = key.ToArray();
        }

        public async Task DeleteAsync(string id)
        {
            Interlocked.Increment(ref Deletes);
            if (BeforeWrite != null)
                await BeforeWrite();
            if (id == _id)
                _key = null;
        }
    }
}
