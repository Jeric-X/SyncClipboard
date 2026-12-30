using SyncClipboard.Core.Commons;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;

namespace SyncClipboard.Test.Client.Encryption;

[TestClass]
public sealed class EncryptionPolicyTests
{
    private sealed class Target : IEncryptionTarget
    {
        public bool RequireEndToEndEncryption { get; set; }
        public bool IsStorage => false;
        public EncryptionMode Mode { get; set; } = new();
        public Task<EncryptionMode> ReadModeAsync(CancellationToken token) => Task.FromResult(Mode);
        public Task<EncryptionChangeResult> InitializeModeAsync(EncryptionMode mode, CancellationToken token)
        {
            Mode = mode;
            return Task.FromResult(EncryptionChangeResult.Applied);
        }
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private static EncryptionMode Setup => new(Enabled: true);
    private ConfigBase Config => new(Path.Combine(_directory.FullName, "config.json"));
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _directory.Delete(true);

    [TestMethod]
    public async Task PlainSyncRespectsLocalPolicyAndUnknownModesBlockSync()
    {
        var target = new Target();
        using var manager = new EncryptionManager(Config);
        var server = new ServerEncryption(target, manager);
        server.Activate(null);
        Assert.IsNull(await server.GetCipherAsync(Token));
        target.RequireEndToEndEncryption = true;
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => server.GetCipherAsync(Token));
        Assert.AreEqual(EncryptionStatus.ModeMismatch, manager.Status);

        target.RequireEndToEndEncryption = false;
        Assert.IsNull(await server.GetCipherAsync(Token));
        foreach (var mode in new[] { new EncryptionMode(Version: 2), new EncryptionMode(Pending: true) })
        {
            target.Mode = mode;
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => server.GetCipherAsync(Token));
        }
    }

    [TestMethod]
    public async Task UnlockingAnOldSessionAfterServerResetRequiresExplicitSetup()
    {
        var target = new Target { RequireEndToEndEncryption = true, Mode = Setup };
        using var manager = new EncryptionManager(Config);
        var server = new ServerEncryption(target, manager);
        server.Activate(null);
        await server.RefreshAsync();
        await server.UnlockAsync("previous password", false);
        await manager.LockAsync();

        // The user submitted the unlock form before the reset notification arrived.
        target.Mode = Setup;
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.UnlockAsync("previous password", false));
        Assert.AreEqual(Setup, target.Mode);
        Assert.AreEqual(EncryptionStatus.Setup, manager.Status);

        await server.UnlockAsync("replacement password", false);
        Assert.AreEqual(EncryptionStatus.Unlocked, manager.Status);
        Assert.IsFalse(manager.State.Remembered);
        Assert.IsNotNull(target.Mode.Check);
    }

    [TestMethod]
    public async Task IndependentTargetsIsolateContentEvenWithTheSamePassword()
    {
        var first = new Target { RequireEndToEndEncryption = true, Mode = Setup };
        var second = new Target { RequireEndToEndEncryption = true, Mode = Setup };
        using var manager = new EncryptionManager(Config);
        var server = new ServerEncryption(first, manager);
        server.Activate(null);
        await server.RefreshAsync();
        await server.UnlockAsync("independent password", false);
        var sender = await server.GetCipherAsync(Token);
        Assert.IsNotNull(sender);
        var source = await new TextProfile("Hello 世界").ToProfileDto(Token);
        using var upload = await sender.SealAsync(source, null, Token);

        server.Deactivate();
        server = new ServerEncryption(second, manager);
        server.Activate(null);
        await server.RefreshAsync();
        await server.UnlockAsync("independent password", false);
        var receiver = await server.GetCipherAsync(Token);
        Assert.IsNotNull(receiver);
        Assert.AreNotEqual(first.Mode.Salt, second.Mode.Salt);
        Assert.ThrowsExactly<System.Security.Cryptography.CryptographicException>(() => receiver.Open(upload.Profile));
        Assert.AreNotEqual(upload.Profile.Hash, receiver.RemoteHash(source.Hash));
    }

    [TestMethod]
    public async Task DuplicateSavedAccountsRequireIndependentUnlocks()
    {
        var first = new AccountConfig { AccountType = OfficialConfig.ConfigTypeName, AccountId = "1" };
        var second = first with { AccountId = "2" };
        var target = new Target { RequireEndToEndEncryption = true, Mode = Setup };
        using var manager = new EncryptionManager(Config);
        var server = new ServerEncryption(target, manager);
        server.Activate(first);
        await server.RefreshAsync();
        await server.UnlockAsync("independent password", false);
        var cipher = await server.GetCipherAsync(Token);
        Assert.IsNotNull(cipher);

        var duplicate = new Target { RequireEndToEndEncryption = true, Mode = target.Mode };
        server.Deactivate();
        server = new ServerEncryption(duplicate, manager);
        server.Activate(second);
        await server.RefreshAsync();
        Assert.ThrowsExactly<ObjectDisposedException>(cipher.VerifyCheck);
        Assert.AreEqual(EncryptionStatus.Locked, manager.Status);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => server.GetCipherAsync(Token));
    }

    [TestMethod]
    public async Task SwitchingAccountDisposesThePreviousKeyAndRestartRequiresUnlock()
    {
        var target = new Target { RequireEndToEndEncryption = true, Mode = Setup };
        using (var manager = new EncryptionManager(Config))
        {
            var server = new ServerEncryption(target, manager);
            server.Activate(null);
            await server.RefreshAsync();
            await server.UnlockAsync("independent password", false);
            var cipher = await server.GetCipherAsync(Token);
            Assert.IsNotNull(cipher);
            var second = new Target();
            server.Deactivate();
            var other = new ServerEncryption(second, manager);
            other.Activate(null);
            Assert.ThrowsExactly<ObjectDisposedException>(cipher.VerifyCheck);
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => server.GetCipherAsync(Token));
            Assert.IsNull(await other.GetCipherAsync(Token));
        }

        using var restarted = new EncryptionManager(Config);
        var restartedServer = new ServerEncryption(target, restarted);
        restartedServer.Activate(null);
        await restartedServer.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Locked, restarted.Status);
    }
}
