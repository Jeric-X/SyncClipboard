using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Core.RemoteServer.Adapter.S3Server;
using SyncClipboard.Core.RemoteServer.Adapter.WebDavServer;
using SyncClipboard.Core.UserServices;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Client.History;

namespace SyncClipboard.Test.Client.Encryption;

[TestClass]
public class EncryptionSettingsTests
{
    public TestContext TestContext { get; set; } = null!;
    private const string Password = " 1234567890 ";

    [TestMethod]
    public void RenamePreservesTheConnectionButPolicyAndCredentialEditsReplaceIt()
    {
        using var fixture = new Fixture();
        var type = WebDavConfig.ConfigTypeName;
        var config = new WebDavConfig { CustomName = "A" };
        fixture.Accounts.SetConfig("1", type, config);
        fixture.Accounts.SelectAccount(new AccountConfig { AccountType = type, AccountId = "1" },
            AccountManager.AccountSelectionOrigin.Manual);
        using var services = new ServiceCollection()
            .AddSingleton(fixture.Config).AddSingleton(fixture.Accounts)
            .AddSingleton(Mock.Of<ILogger>()).AddSingleton(Mock.Of<ITrayIcon>()).AddSingleton(Mock.Of<IProfileEnv>())
            .AddKeyedSingleton<ServerAdapterFactory>(type, (_, _) => _ => Mock.Of<IStorageBasedServerAdapter>())
            .BuildServiceProvider();
        using var factory = new RemoteClipboardServerFactory(services);
        var initial = factory.Current;
        var changes = 0;
        factory.CurrentServerChanged += (_, _) => changes++;

        fixture.Accounts.SetConfig("1", type, config with { CustomName = "B" });
        Assert.AreSame(initial, factory.Current);
        Assert.AreEqual(0, changes);

        config.RequireEndToEndEncryption = true;
        fixture.Accounts.SetConfig("1", type, config);
        var encrypted = factory.Current;
        Assert.AreNotSame(initial, encrypted);
        fixture.Accounts.SetConfig("1", type, config with { Password = "new login" });
        Assert.AreNotSame(encrypted, factory.Current);
        Assert.AreEqual(2, changes);
    }

    [TestMethod]
    public async Task RefreshAfterServerEnablesEncryptionShowsSetupWithoutReloadingServices()
    {
        using var fixture = new Fixture();
        fixture.Remote.Mode = new();
        await fixture.Settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.AreEqual(EncryptionStatus.ModeMismatch, fixture.Settings.EncryptionSettings.Status);
        var service = new Mock<IService>();
        _ = new ServiceManager([service.Object], fixture.Config);

        fixture.Remote.Mode = new(Enabled: true);
        await fixture.Settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(fixture.Settings.EncryptionSettings.ShowPassword);
        service.Verify(s => s.Load(), Times.Never);

        fixture.Settings.SyncEnable = !fixture.Settings.SyncEnable;
        service.Verify(s => s.Load(), Times.AtLeastOnce);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task RefreshWhileWaitingForSetupStillLoadsLocalHistoryAndShowsNextStep()
    {
        using var fixture = new Fixture();
        await fixture.Server.RefreshAsync();
        await using var history = await HistoryViewModelPagingTests.Fixture.CreateAsync(
            TestContext.CancellationTokenSource.Token, services => services.AddSingleton(fixture.Manager));
        var server = new Mock<IRemoteClipboardServer>();
        var remoteHistory = server.As<IOfficialSyncServer>();
        history.SetServer(server.Object);

        await history.ViewModel.Browser.Refresh();

        Assert.IsNotEmpty(history.Records);
        Assert.IsTrue(history.ViewModel.Notifications.ShowInfoBar);
        Assert.AreEqual(Strings.EncryptionSetupPaused, history.ViewModel.Notifications.InfoBarMessage);
        remoteHistory.Verify(s => s.GetServerTimeAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task LateFailureFromPreviousAccountCannotBlockRefreshOrReplaceTheNewPage()
    {
        using var fixture = new Fixture();
        var late = new TaskCompletionSource<EncryptionMode>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Remote.Read = () => late.Task;
        var previous = fixture.Settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsFalse(previous.IsCompleted);
        fixture.Settings.SelectedAccount = fixture.Settings.SavedAccounts.Single(a => a.AccountId == "2");
        fixture.RequireEncryption();
        var next = new Target(fixture.Config, fixture.Accounts);
        fixture.Activate(next, fixture.Config.GetConfig<AccountConfig>());
        try
        {
            await fixture.Settings.RefreshEncryptionCommand.ExecuteAsync(null)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);
            Assert.IsTrue(fixture.Settings.EncryptionSettings.ConfirmPassword);
        }
        finally
        {
            late.SetException(new HttpRequestException());
            await previous;
        }

        Assert.IsFalse(fixture.Settings.HasEncryptionError);
        Assert.IsTrue(fixture.Settings.EncryptionSettings.ConfirmPassword);
        Assert.IsTrue(fixture.Settings.IsEncryptionIdle);
        Assert.IsNotEmpty(fixture.Settings.EncryptionFeedback);
    }

    [TestMethod]
    public async Task ConcurrentFirstSetupRefreshesAndAcceptsTheWinningPassword()
    {
        using var winner = new Fixture();
        await winner.Server.RefreshAsync();
        await winner.Server.UnlockAsync(Password, false);
        using var second = new Fixture();
        await second.Settings.RefreshEncryptionCommand.ExecuteAsync(null);
        second.Remote.Initialize = _ =>
        {
            second.Remote.Mode = winner.Remote.Mode;
            return Task.FromResult(EncryptionChangeResult.Changed);
        };
        await second.Settings.SubmitEncryptionPasswordAsync("second password", "second password", false);
        Assert.AreEqual(Strings.EncryptionSetupConflict, second.Settings.EncryptionError);
        Assert.IsFalse(second.Settings.EncryptionSettings.ConfirmPassword);
        Assert.IsTrue(second.Settings.EncryptionSettings.ShowPassword);
        await second.Settings.SubmitEncryptionPasswordAsync(Password, "", false);
        Assert.IsTrue(second.Settings.EncryptionSettings.IsActive);
        Assert.IsFalse(second.Settings.HasEncryptionError);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("bad")]
    [DataRow("sc1.AA==")]
    public async Task BrokenOfficialCheckDirectsTheUserToWebSettings(string check)
    {
        using var fixture = new Fixture();
        fixture.Remote.Mode = new(true, Check: check, Salt: "AAECAwQFBgcICQoLDA0ODw==");
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);

        Assert.IsTrue(settings.ShowEncryptionEntry);
        Assert.IsTrue(settings.EncryptionSettings.IsBlocked);
        Assert.IsTrue(settings.EncryptionSettings.ShowWebSettings);
        Assert.AreEqual(Strings.EncryptionInvalidCheck, settings.EncryptionSettings.Description);
        Assert.IsFalse(settings.EncryptionSettings.ShowPassword);
        Assert.IsFalse(settings.EncryptionSettings.CanResetStorage);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() =>
            fixture.Server.GetCipherAsync(TestContext.CancellationTokenSource.Token));
    }

    [TestMethod]
    public async Task SignInFailureGivesAccountAdviceAndSuccessfulRefreshClearsIt()
    {
        using var fixture = new Fixture(encryptionEnabled: false);
        var settings = fixture.Settings;
        fixture.Remote.Failure = new HttpRequestException("Private request details", null, System.Net.HttpStatusCode.Unauthorized);
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(settings.EncryptionSettings.IsBlocked);
        Assert.AreEqual(Strings.EncryptionAuthError, settings.EncryptionSettings.Description);
        Assert.IsFalse(settings.EncryptionSettings.ShowPassword);
        Assert.AreEqual(string.Empty, settings.EncryptionFeedback);

        fixture.Remote.Failure = null;
        fixture.Remote.Mode = new();
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsFalse(settings.EncryptionSettings.IsBlocked);
        Assert.AreEqual(Strings.EncryptionPlain, settings.EncryptionSettings.Description);
        Assert.IsFalse(string.IsNullOrEmpty(settings.EncryptionFeedback));
    }

    [TestMethod]
    public async Task FirstDeviceRequiresConfirmationAndCanLockAndUnlockWithoutSavingThePassword()
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(settings.EncryptionSettings.ConfirmPassword);
        await settings.SubmitEncryptionPasswordAsync("short", "short", false);
        await settings.SubmitEncryptionPasswordAsync(Password, Password.Trim(), false);
        Assert.IsNull(fixture.Remote.Mode.Check);
        Assert.AreEqual(Strings.EncryptionPasswordMismatch, settings.EncryptionError);
        await settings.SubmitEncryptionPasswordAsync(Password, Password, false);
        Assert.IsNotNull(fixture.Remote.Mode.Check);
        Assert.IsTrue(settings.EncryptionSettings.CanForget);
        var original = fixture.Remote.Mode;
        await settings.ForgetEncryptionKeyCommand.ExecuteAsync(null);
        Assert.IsTrue(settings.EncryptionSettings.ShowPassword);
        Assert.IsFalse(settings.EncryptionSettings.ConfirmPassword);
        await settings.SubmitEncryptionPasswordAsync(Password.Trim(), "", false);
        Assert.AreEqual(EncryptionStatus.Locked, fixture.Manager.Status);
        Assert.AreEqual(Strings.EncryptionInvalidPassword, settings.EncryptionError);
        await settings.SubmitEncryptionPasswordAsync(Password, "", false);
        Assert.IsFalse(settings.HasEncryptionError);
        Assert.AreEqual(EncryptionStatus.Unlocked, fixture.Manager.Status);
        Assert.AreEqual(original, fixture.Remote.Mode);
        Assert.IsFalse(File.ReadAllText(fixture.Config.Path).Contains(Password, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ServerResetGuidesUnlockedDeviceThroughSetupAndOtherDevicesThroughUnlock()
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        await settings.SubmitEncryptionPasswordAsync(Password, Password, false);
        Assert.IsFalse(settings.EncryptionSettings.ShowPassword);
        Assert.IsFalse(settings.EncryptionSettings.IsBlocked);
        Assert.AreEqual(Strings.EncryptionLock, settings.EncryptionSettings.ForgetText);
        var previous = fixture.Remote.Mode;

        fixture.Remote.Mode = new(Enabled: true);
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(settings.EncryptionSettings.IsBlocked);
        Assert.IsTrue(settings.EncryptionSettings.ConfirmPassword);
        Assert.AreEqual(Strings.EncryptionStatusSetup, settings.EncryptionSettings.Heading);
        await settings.SubmitEncryptionPasswordAsync("another password", "another password", false);
        var next = fixture.Remote.Mode;
        Assert.AreNotEqual(previous.Salt, next.Salt);

        using var other = new Fixture();
        other.Remote.Mode = next;
        await other.Settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.AreEqual(Strings.EncryptionStatusLocked, other.Settings.EncryptionSettings.Heading);
        Assert.IsFalse(other.Settings.EncryptionSettings.ConfirmPassword);
        await other.Settings.SubmitEncryptionPasswordAsync("another password", "", false);
        Assert.AreEqual(EncryptionStatus.Unlocked, other.Manager.Status);
    }

    [TestMethod]
    public void ServerSettingsLinkPreservesBasePathAndExcludesCredentials()
    {
        Assert.AreEqual("https://example.org/sync/settings/account",
            SyncSettingViewModel.GetWebSettingsAddress("https://example.org/sync/?q=private#fragment")?.AbsoluteUri);
        Assert.IsNull(SyncSettingViewModel.GetWebSettingsAddress("https://user:password@example.org/"));
        Assert.IsNull(SyncSettingViewModel.GetWebSettingsAddress("file:///tmp/path"));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task OfficialModeMismatchPausesSyncAndExplainsWhichSideIsDisabled(bool local, bool remote)
    {
        using var fixture = new Fixture(encryptionEnabled: local);
        var settings = fixture.Settings;
        fixture.Remote.Mode = new(Enabled: remote);
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);

        var state = settings.EncryptionSettings;
        Assert.AreEqual(EncryptionStatus.ModeMismatch, state.Status);
        Assert.IsTrue(settings.ShowEncryptionEntry);
        Assert.AreEqual(Strings.EncryptionPaused, state.EntryStatus);
        Assert.AreEqual(local ? Strings.EncryptionPlainBlocked : Strings.EncryptionLocalDisabled, state.Description);
        Assert.AreEqual(local, state.ShowWebSettings);
        Assert.IsFalse(state.ShowPassword);
        Assert.IsFalse(state.CanResetStorage);
        Assert.IsFalse(state.CanClearStorage);
        Assert.IsFalse(settings.ShowStorageMismatch);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() =>
            fixture.Server.GetCipherAsync(TestContext.CancellationTokenSource.Token));
    }

    [TestMethod]
    public async Task EncryptionEntryFollowsTheSelectedAccount()
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings;
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(settings.ShowEncryptionEntry);
        Assert.AreEqual(Strings.EncryptionNeedsSetup, settings.EncryptionSettings.EntryStatus);
        await settings.SubmitEncryptionPasswordAsync(Password, Password, false);
        Assert.IsTrue(settings.ShowEncryptionEntry);
        Assert.AreEqual(Strings.EncryptionActive, settings.EncryptionSettings.EntryStatus);

        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountId == "2");
        Assert.IsFalse(settings.ShowEncryptionEntry);
        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountId == "1");
        Assert.IsTrue(settings.ShowEncryptionEntry);
        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountId.Length == 0);
        Assert.IsFalse(settings.ShowEncryptionEntry);
    }

    [TestMethod]
    public async Task RequiredEncryptionFollowsTheSelectedAccountAndBlocksPlainSyncOnlyThere()
    {
        using var fixture = new Fixture(encryptionEnabled: false);
        var settings = fixture.Settings;
        fixture.Remote.Mode = new();
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsFalse(settings.ShowEncryptionEntry);
        fixture.RequireEncryption();
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() =>
            fixture.Server.GetCipherAsync(CancellationToken.None));

        fixture.Accounts.SelectAccount(new AccountConfig { AccountId = "2", AccountType = OfficialConfig.ConfigTypeName },
            AccountManager.AccountSelectionOrigin.Automatic);
        fixture.Activate(fixture.Remote, fixture.Config.GetConfig<AccountConfig>());
        Assert.IsFalse(settings.RequireEndToEndEncryption);
        Assert.IsNull(await fixture.Server.GetCipherAsync(CancellationToken.None));
        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountId == "1");
        fixture.Activate(fixture.Remote, fixture.Config.GetConfig<AccountConfig>());
        Assert.IsTrue(settings.RequireEndToEndEncryption);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() =>
            fixture.Server.GetCipherAsync(CancellationToken.None));
    }

    [TestMethod]
    [DataRow(WebDavConfig.ConfigTypeName)]
    [DataRow(S3Config.ConfigTypeName)]
    public void EditingAnAccountUpdatesItsSwitchWithoutAffectingAnotherTypeWithTheSameId(string type)
    {
        using var fixture = new Fixture(encryptionEnabled: false);
        var settings = fixture.Settings;
        IAdapterConfig storage = type == S3Config.ConfigTypeName
            ? new S3Config { BucketName = "example" }
            : new WebDavConfig { RemoteURL = "https://example.org/" };
        storage.CustomName = "Storage";
        fixture.Accounts.SetConfig("1", type, storage);
        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountType == type);
        fixture.RequireEncryption();
        var stored = (IAdapterConfig)fixture.Accounts.GetConfig(type, "1")!;
        Assert.IsTrue(stored.RequireEndToEndEncryption);
        Assert.IsTrue(settings.ShowEncryptionEntry);
        storage.RequireEndToEndEncryption = true;
        Assert.AreEqual(storage, stored);

        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.DisplayName == "First");
        Assert.IsFalse(settings.RequireEndToEndEncryption);
        settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountType == type);
        Assert.IsTrue(settings.RequireEndToEndEncryption);
        storage.RequireEndToEndEncryption = false;
        fixture.Accounts.SetConfig("1", type, storage);
        Assert.IsFalse(settings.RequireEndToEndEncryption);
        Assert.IsFalse(settings.EncryptionSettings.Required);
        Assert.IsFalse(settings.ShowEncryptionEntry);
    }

    [TestMethod]
    public async Task RequiredEncryptionStillAllowsInitializingNewStorage()
    {
        using var fixture = new Fixture(encryptionEnabled: false);
        var settings = fixture.Settings;
        fixture.Remote.IsStorage = true;
        fixture.Activate(fixture.Remote, fixture.Config.GetConfig<AccountConfig>());
        fixture.Remote.Mode = new();
        fixture.RequireEncryption();
        await settings.RefreshEncryptionCommand.ExecuteAsync(null);
        Assert.IsTrue(fixture.Remote.RequireEndToEndEncryption);
        Assert.IsTrue(settings.EncryptionSettings.CanEnableStorage);
        await settings.SubmitEncryptionPasswordAsync(Password, "different", false);
        Assert.IsFalse(fixture.Remote.Mode.Enabled);
        await settings.SubmitEncryptionPasswordAsync(Password, Password, false);
        Assert.IsTrue(fixture.Remote.Mode.Enabled);
        Assert.IsNotNull(fixture.Remote.Mode.Check);
        Assert.AreEqual(EncryptionStatus.Unlocked, fixture.Manager.Status);
    }

    public sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        private readonly ConfigurationTestServices _services = new();
        internal Target Remote { get; }
        internal ServerEncryption Server { get; private set; } = null!;

        internal void Activate(IEncryptionTarget target, AccountConfig account)
        {
            Server?.Deactivate();
            Server = new ServerEncryption(target, Manager);
            Server.Activate(account);
        }
        public AccountManager Accounts { get; }
        internal ConfigManager Config { get; }
        internal EncryptionManager Manager { get; }
        internal Mock<IMainWindowDialog> Dialog { get; } = new();
        public MainViewModel Main { get; }
        public SyncSettingViewModel Settings { get; }

        public Fixture(IThreadDispatcher? ui = null, bool encryptionEnabled = true) : this(ui, null, encryptionEnabled) { }

        internal Fixture(IThreadDispatcher? ui, IDesktopKeyStore? keyStore, bool encryptionEnabled = true)
        {
            Directory.CreateDirectory(_directory);
            Config = new ConfigManager(Path.Combine(_directory, "SyncClipboard.json"), _services.Upgrader);
            Manager = new EncryptionManager(Config, keyStore);
            Accounts = new AccountManager(Config, Mock.Of<ILogger>(), Manager);
            Remote = new Target(Config, Accounts);
            Accounts.SetConfig("1", OfficialConfig.ConfigTypeName, new OfficialConfig
            {
                CustomName = "First",
                RemoteURL = "https://first.example.org",
                RequireEndToEndEncryption = encryptionEnabled
            });
            Accounts.SetConfig("2", OfficialConfig.ConfigTypeName, new OfficialConfig { CustomName = "Second" });
            Accounts.SelectAccount(new AccountConfig { AccountId = "1", AccountType = OfficialConfig.ConfigTypeName },
                AccountManager.AccountSelectionOrigin.Manual);
            var dispatcher = new Mock<IThreadDispatcher>();
            dispatcher.Setup(d => d.RunOnMainThreadAsync(It.IsAny<Action>())).Returns((Action action) =>
            {
                action();
                return Task.CompletedTask;
            });
            var automatic = new NetworkAccountSwitchService(Config, Accounts, null!, null!, Mock.Of<ILogger>());
            Activate(Remote, Config.GetConfig<AccountConfig>());
            Main = new MainViewModel(Mock.Of<IServiceProvider>(), Config);
            Settings = new SyncSettingViewModel(Config, Main, Accounts, Dialog.Object,
                ui ?? dispatcher.Object, automatic, Manager, () => Server);
        }

        public void RequireEncryption()
        {
            var account = Config.GetConfig<AccountConfig>();
            var config = (IAdapterConfig)Accounts.GetConfig(account.AccountType, account.AccountId)!;
            config.RequireEndToEndEncryption = true;
            Accounts.SetConfig(account.AccountId, account.AccountType, config);
        }

        public void Dispose()
        {
            Manager.Dispose();
            _services.Dispose();
            Directory.Delete(_directory, true);
        }
    }

    internal sealed class Target(ConfigManager config, AccountManager accounts) : IEncryptionTarget
    {
        public bool RequireEndToEndEncryption
        {
            get
            {
                var selected = config.GetConfig<AccountConfig>();
                return accounts.GetConfig(selected.AccountType, selected.AccountId) is IAdapterConfig
                {
                    RequireEndToEndEncryption: true
                };
            }
        }

        public bool IsStorage { get; set; }
        public EncryptionMode Mode { get; set; } = new(Enabled: true);
        public Exception? Failure { get; set; }
        internal Func<Task<EncryptionMode>>? Read { get; set; }
        internal Func<EncryptionMode, Task<EncryptionChangeResult>>? Initialize { get; set; }
        public Task<EncryptionMode> ReadModeAsync(CancellationToken token) =>
            Read?.Invoke() ?? (Failure is null ? Task.FromResult(Mode) : Task.FromException<EncryptionMode>(Failure));
        public Task<EncryptionChangeResult> InitializeModeAsync(EncryptionMode mode, CancellationToken token)
        {
            if (Initialize != null)
                return Initialize(mode);
            Mode = mode;
            return Task.FromResult(EncryptionChangeResult.Applied);
        }
    }
}
