using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace SyncClipboard.Core.Encryption;

internal interface IDesktopKeyStore
{
    Task<byte[]?> ReadAsync(string id);
    Task SaveAsync(string id, byte[] key);
    Task DeleteAsync(string id);
}

// Only a derived key goes to the local OS vault. Keychain and Secret Service can
// prompt for access, so never call them on the UI thread.
internal sealed partial class DesktopKeyStore : IDesktopKeyStore
{
    internal static DesktopKeyStore Instance { get; } = new();

    private const int KeySize = 32;

    private static void ValidateKey(byte[] key)
    {
        if (key.Length != KeySize)
            throw new ArgumentException("Invalid encryption key length.", nameof(key));
    }

    public Task<byte[]?> ReadAsync(string id) => Task.Run(() =>
    {
        var keyId = ValidateId(id);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var data = File.ReadAllBytes(WindowsPath(keyId));
                var key = ProtectedData.Unprotect(data, keyId.ToByteArray(), DataProtectionScope.CurrentUser);
                if (key.Length == KeySize)
                    return key;
                CryptographicOperations.ZeroMemory(key);
            }
            if (OperatingSystem.IsMacOS())
                return Keychain.Read(id);
            if (OperatingSystem.IsLinux())
                return SecretService.Read(id);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // No local entry exists.
        }
        return null;
    });

    public Task SaveAsync(string id, byte[] key) => Task.Run(() =>
    {
        var keyId = ValidateId(id);
        ValidateKey(key);

        if (OperatingSystem.IsWindows())
            SaveWindows(keyId, key);
        else if (OperatingSystem.IsMacOS())
            Keychain.Save(id, key);
        else if (OperatingSystem.IsLinux())
            SecretService.Save(id, key);
        else
            throw new PlatformNotSupportedException();
    });

    public Task DeleteAsync(string id) => Task.Run(() =>
    {
        var keyId = ValidateId(id);
        if (OperatingSystem.IsWindows())
        {
            var path = WindowsPath(keyId);
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
                // Nothing was saved on this device.
            }
        }
        else if (OperatingSystem.IsMacOS())
            Keychain.Delete(id);
        else if (OperatingSystem.IsLinux())
            SecretService.Delete(id);
        else
            throw new PlatformNotSupportedException();
    });

    private static Guid ValidateId(string id)
    {
        if (!Guid.TryParseExact(id, "D", out var value) || value == Guid.Empty || value.ToString("D") != id)
            throw new ArgumentException("Invalid key identifier.", nameof(id));
        return value;
    }

    private static string WindowsPath(Guid id)
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(root))
            throw new DirectoryNotFoundException();
        return Path.Combine(root, "SyncClipboard", "Keys", $"{id:D}.bin");
    }

    [SupportedOSPlatform("windows")]
    private static void SaveWindows(Guid id, byte[] key)
    {
        var data = ProtectedData.Protect(key, id.ToByteArray(), DataProtectionScope.CurrentUser);
        string path = WindowsPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Path.GetRandomFileName();
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
