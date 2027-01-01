using SyncClipboard.Core.Encryption;
using System.Runtime.InteropServices;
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
    [TestCategory("PlatformLinux")]
    public void LinuxVaultFailureDoesNotOfferFileStorageForAuthorizationOrOrdinaryErrors()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Linux.");
            return;
        }

        Assert.IsTrue(DesktopKeyStore.IsLinuxKeyringUnavailable(new DllNotFoundException()));
        Assert.IsTrue(DesktopKeyStore.IsLinuxKeyringUnavailable(new EntryPointNotFoundException()));
        Assert.IsTrue(DesktopKeyStore.IsLinuxKeyringUnavailable(new PlatformNotSupportedException()));
        Assert.IsFalse(DesktopKeyStore.IsLinuxKeyringUnavailable(new UnauthorizedAccessException()));
        Assert.IsFalse(DesktopKeyStore.IsLinuxKeyringUnavailable(new OperationCanceledException()));
        Assert.IsFalse(DesktopKeyStore.IsLinuxKeyringUnavailable(new IOException()));
    }

    [TestMethod]
    [TestCategory("PlatformLinux")]
    public void LinuxSecretServiceRecognizesDbusNotSupportedWithoutTreatingDenialAsUnavailable()
    {
        if (!OperatingSystem.IsLinux() || !NativeLibrary.TryLoad(GIO, out var library))
        {
            Assert.Inconclusive("Requires Linux with GIO.");
            return;
        }
        try
        {
            // Register the D-Bus error domain before translating the remote error names.
            _ = g_dbus_error_quark();
            Check("NotSupported", true);
            Check("ServiceUnknown", true);
            Check("NameHasNoOwner", true);
            Check("AccessDenied", false);
            Check("AuthFailed", false);
            Check("Timeout", false);
            Check("Failed", false);
            Check("Disconnected", false); // Code 15 only means unsupported in the GIO domain.
        }
        finally
        {
            NativeLibrary.Free(library);
        }

        static void Check(string name, bool unavailable)
        {
            var error = g_dbus_error_new_for_dbus_error("org.freedesktop.DBus.Error." + name, "Test");
            Assert.AreNotEqual(nint.Zero, error);
            if (unavailable)
                Assert.ThrowsExactly<PlatformNotSupportedException>(() => DesktopKeyStore.CheckSecretServiceError(error));
            else
                Assert.ThrowsExactly<IOException>(() => DesktopKeyStore.CheckSecretServiceError(error));
        }
    }

    private const string GIO = "libgio-2.0.so.0";

    [DllImport(GIO)] private static extern uint g_dbus_error_quark();
    [DllImport(GIO, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern nint g_dbus_error_new_for_dbus_error(string name, string message);

    [TestMethod]
    [TestCategory("PlatformLinux")]
    public async Task LinuxFileStoreReplacesOnlyTheSelectedKeyWithPrivatePermissions()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Linux.");
            return;
        }

        var home = Directory.CreateTempSubdirectory();
        try
        {
            var store = new DesktopKeyStore.LinuxFileKeyStore(home.FullName);
            string first = NewId();
            string second = NewId();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            byte[] replacement = RandomNumberGenerator.GetBytes(32);

            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.SaveAsync("../invalid", key));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.SaveAsync(first, new byte[33]));
            Assert.IsNull(await store.ReadAsync(first));
            await store.DeleteAsync(first);
            Assert.IsEmpty(home.GetFileSystemInfos());

            await store.SaveAsync(first, key);
            await store.SaveAsync(second, key);
            string directory = home.GetDirectories().Single().FullName;
            string file = Path.Combine(directory, first + ".bin");
            const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.AreEqual(fileMode | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
            Assert.AreEqual(fileMode, File.GetUnixFileMode(file));

            using var original = File.OpenRead(file);
            await store.SaveAsync(first, replacement);
            byte[] before = new byte[32];
            original.ReadExactly(before);
            CollectionAssert.AreEqual(key, before);
            CollectionAssert.AreEqual(replacement, await store.ReadAsync(first));
            Assert.AreEqual(fileMode, File.GetUnixFileMode(file));

            await store.DeleteAsync(first);
            Assert.IsNull(await store.ReadAsync(first));
            CollectionAssert.AreEqual(key, await store.ReadAsync(second));
            await store.DeleteAsync(second);
            Assert.IsEmpty(Directory.GetFileSystemEntries(directory));
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    [TestMethod]
    [TestCategory("PlatformLinux")]
    public async Task LinuxFileStoreRejectsUnsafePermissionsAndSymbolicLinks()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Linux.");
            return;
        }

        var home = Directory.CreateTempSubdirectory();
        try
        {
            var store = new DesktopKeyStore.LinuxFileKeyStore(home.FullName);
            string id = NewId();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            await store.SaveAsync(id, key);
            string directory = home.GetDirectories().Single().FullName;
            string file = Path.Combine(directory, id + ".bin");

            async Task AssertRefused()
            {
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => store.ReadAsync(id));
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => store.SaveAsync(id, new byte[32]));
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => store.DeleteAsync(id));
            }

            var mode = File.GetUnixFileMode(directory);
            File.SetUnixFileMode(directory, mode | UnixFileMode.OtherExecute);
            await AssertRefused();
            File.SetUnixFileMode(directory, mode);

            mode = File.GetUnixFileMode(file);
            File.SetUnixFileMode(file, mode | UnixFileMode.GroupRead);
            await AssertRefused();
            File.SetUnixFileMode(file, mode);

            string target = Path.Combine(home.FullName, "original");
            File.Move(file, target);
            File.CreateSymbolicLink(file, target);
            await AssertRefused();
            File.Delete(file);
            File.Move(target, file);

            Directory.Move(directory, target);
            Directory.CreateSymbolicLink(directory, target);
            await AssertRefused();
            CollectionAssert.AreEqual(key, File.ReadAllBytes(Path.Combine(target, id + ".bin")));
        }
        finally
        {
            home.Delete(recursive: true);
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
