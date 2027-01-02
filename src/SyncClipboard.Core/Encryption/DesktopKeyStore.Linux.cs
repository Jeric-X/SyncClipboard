using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SyncClipboard.Core.Encryption;

internal sealed partial class DesktopKeyStore
{
    // Only an explicit, per-account choice may select this store. Never retry a vault operation here.
    internal static IDesktopKeyStore LinuxFile { get; } = new LinuxFileKeyStore();

    internal static bool IsLinuxKeyringUnavailable(Exception error) =>
        OperatingSystem.IsLinux() && error.GetBaseException() is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or PlatformNotSupportedException;

    private const string GLib = "libglib-2.0.so.0";
    private const string GIO = "libgio-2.0.so.0";

    // Takes ownership of a GError returned by libsecret. Never offer file storage on denial,
    // cancellation, timeout or an unclassified failure.
    internal static void CheckSecretServiceError(nint error)
    {
        if (error == 0)
            return;
        try
        {
            const int serviceUnknown = 2;
            const int nameHasNoOwner = 3;
            const int dbusNotSupported = 7;
            const int ioNotSupported = 15;
            uint dbus = g_dbus_error_quark();
            if (g_error_matches(error, dbus, serviceUnknown) != 0 ||
                g_error_matches(error, dbus, nameHasNoOwner) != 0 ||
                g_error_matches(error, dbus, dbusNotSupported) != 0 ||
                g_error_matches(error, g_io_error_quark(), ioNotSupported) != 0)
            {
                throw new PlatformNotSupportedException("Secret Service is not supported.");
            }
            throw new IOException("Secret Service operation failed.");
        }
        finally
        {
            g_error_free(error);
        }
    }

    [DllImport(GLib)] private static extern void g_error_free(nint error);
    [DllImport(GLib)] private static extern int g_error_matches(nint error, uint domain, int code);
    [DllImport(GIO)] private static extern uint g_dbus_error_quark();
    [DllImport(GIO)] private static extern uint g_io_error_quark();

    // libsecret >= 0.19.0. Use its binary API so the key is never converted to a string.
    private static class SecretService
    {
        private const string Secret = "libsecret-1.so.0";
        private const int SearchAll = 2;
        private const int SearchUnlock = 4;
        private static readonly nint GLibLibrary = NativeLibrary.Load(GLib);
        private static readonly nint UnrefObject =
            NativeLibrary.GetExport(NativeLibrary.Load("libgobject-2.0.so.0"), "g_object_unref");

        public static byte[]? Read(string id)
        {
            using var attributes = new Attributes(id);
            var value = secret_password_lookupv_binary_sync(0, attributes.Handle, 0, out var error);
            CheckSecretServiceError(error);
            if (value == 0)
                return null;
            try
            {
                var bytes = secret_value_get(value, out var length);
                if (length != KeySize)
                    return null;
                byte[] key = new byte[KeySize];
                Marshal.Copy(bytes, key, 0, KeySize);
                return key;
            }
            finally
            {
                secret_value_unref(value);
            }
        }

        public static void Save(string id, byte[] key)
        {
            using var attributes = new Attributes(id);
            var value = secret_value_new(key, key.Length, "application/octet-stream");
            if (value == 0)
                throw new IOException("Failed to allocate secret.");
            try
            {
                int result = secret_password_storev_binary_sync(0, attributes.Handle, 0, "SyncClipboard E2EE", value, 0, out var error);
                CheckSecretServiceError(error);
                if (result == 0)
                    throw new IOException("Could not store encryption key.");
            }
            finally
            {
                secret_value_unref(value);
            }
        }

        public static void Delete(string id)
        {
            using var attributes = new Attributes(id);
            // Search includes locked matches even if the user declines to unlock them.
            if (!HasMatches(attributes.Handle, SearchAll | SearchUnlock))
                return;

            var removed = secret_password_clearv_sync(0, attributes.Handle, 0, out var error);
            CheckSecretServiceError(error);
            // Clear only removes unlocked items. Check for leftovers without prompting again.
            if (removed == 0 || HasMatches(attributes.Handle, SearchAll))
                throw new IOException("Could not remove encryption key.");
        }

        private static bool HasMatches(nint attributes, int flags)
        {
            var items = secret_password_searchv_sync(0, attributes, flags, 0, out var error);
            CheckSecretServiceError(error);
            if (items == 0)
                return false;
            g_list_free_full(items, UnrefObject);
            return true;
        }

        private sealed class Attributes : IDisposable
        {
            private readonly nint _name = Marshal.StringToCoTaskMemUTF8("syncclipboard-e2ee-id");
            private readonly nint _id;
            public nint Handle { get; } = g_hash_table_new(NativeLibrary.GetExport(GLibLibrary, "g_str_hash"),
                NativeLibrary.GetExport(GLibLibrary, "g_str_equal"));

            public Attributes(string id)
            {
                _id = Marshal.StringToCoTaskMemUTF8(id);
                _ = g_hash_table_insert(Handle, _name, _id);
            }

            public void Dispose()
            {
                g_hash_table_unref(Handle);
                Marshal.FreeCoTaskMem(_name);
                Marshal.FreeCoTaskMem(_id);
            }
        }

        [DllImport(GLib)] private static extern nint g_hash_table_new(nint hash, nint equal);
        [DllImport(GLib)] private static extern int g_hash_table_insert(nint table, nint key, nint value);
        [DllImport(GLib)] private static extern void g_hash_table_unref(nint table);
        [DllImport(GLib)] private static extern void g_list_free_full(nint list, nint freeFunc);
        [DllImport(Secret, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern nint secret_value_new(byte[] bytes, nint length, string contentType);
        [DllImport(Secret)] private static extern nint secret_value_get(nint value, out nuint length);
        [DllImport(Secret)] private static extern void secret_value_unref(nint value);
        [DllImport(Secret, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern int secret_password_storev_binary_sync(nint schema, nint attributes,
            nint collection, string label, nint value, nint cancellable, out nint error);
        [DllImport(Secret)]
        private static extern nint secret_password_lookupv_binary_sync(nint schema, nint attributes,
            nint cancellable, out nint error);
        [DllImport(Secret)]
        private static extern nint secret_password_searchv_sync(nint schema, nint attributes, int flags,
            nint cancellable, out nint error);
        [DllImport(Secret)]
        private static extern int secret_password_clearv_sync(nint schema, nint attributes,
            nint cancellable, out nint error);
    }

    // These are raw root keys, protected only by Linux file permissions. Walk from / without
    // following symlinks and keep operations relative to the checked directory descriptor.
    internal sealed class LinuxFileKeyStore(string? home = null) : IDesktopKeyStore
    {
        private const string DirectoryName = ".syncclipboard-keys";
        private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
        private const ushort RegularFile = 0x8000;
        private const ushort DirectoryType = 0x4000;
        private const int Missing = 2;
        private const int Exists = 17;
        private const int CloseOnExec = 1 << 19;
        private const int PathOnly = 1 << 21;
        private const int NonBlocking = 1 << 11;
        private const int CreateExclusiveWrite = 1 | 1 << 6 | 1 << 7; // O_WRONLY | O_CREAT | O_EXCL
        private static int NoFollow => RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 1 << 17,
            Architecture.Arm64 => 1 << 15,
            _ => throw new PlatformNotSupportedException()
        };

        public Task<byte[]?> ReadAsync(string id) => Task.Run(() =>
        {
            var name = FileName(id);
            using var directory = OpenDirectory(false);
            if (directory == null || !CheckFile(directory, name))
                return null;
            using var file = Open(directory, name, NonBlocking | NoFollow | CloseOnExec);
            if (!CheckFile(file, "", KeySize))
                throw new IOException("Missing key file.");
            byte[] key = new byte[KeySize];
            try
            {
                if (RandomAccess.Read(file, key, 0) != KeySize)
                    throw new IOException("Incomplete key file.");
                return key;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(key);
                throw;
            }
        });

        public Task SaveAsync(string id, byte[] key) => Task.Run(() =>
        {
            var name = FileName(id);
            ValidateKey(key);
            using var directory = OpenDirectory(true) ?? throw new IOException("Missing key directory.");
            CheckFile(directory, name);
            var temporary = $".{Guid.NewGuid():N}.tmp";
            using var file = Open(directory, temporary, CreateExclusiveWrite | NoFollow | CloseOnExec, PrivateFile);
            try
            {
                if (!CheckFile(file, "", 0))
                    throw new IOException("Missing temporary key file.");
                RandomAccess.Write(file, key, 0);
                RandomAccess.FlushToDisk(file);
                if (renameat(directory, temporary, directory, name) != 0)
                    throw Error();
            }
            catch
            {
                _ = unlinkat(directory, temporary, 0);
                throw;
            }
        });

        public Task DeleteAsync(string id) => Task.Run(() =>
        {
            var name = FileName(id);
            using var directory = OpenDirectory(false);
            if (directory == null || !CheckFile(directory, name))
                return;
            if (unlinkat(directory, name, 0) != 0 && Marshal.GetLastPInvokeError() != Missing)
                throw Error();
        });

        private static string FileName(string id)
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException();
            return $"{ValidateId(id):D}.bin";
        }

        private SafeFileHandle? OpenDirectory(bool create)
        {
            uint user = geteuid();
            using var parent = OpenHome(user);
            if (create && mkdirat(parent, DirectoryName, PrivateDirectory) != 0 && Marshal.GetLastPInvokeError() != Exists)
                throw Error();
            if (!create && Inspect(parent, DirectoryName) == null)
                return null;

            var directory = Open(parent, DirectoryName, PathOnly | NoFollow | CloseOnExec);
            try
            {
                var entry = Inspect(directory, "");
                if (entry?.User != user || entry.Value.Mode != (DirectoryType | (ushort)PrivateDirectory))
                    throw new UnauthorizedAccessException("Unsafe key directory.");
                return directory;
            }
            catch
            {
                directory.Dispose();
                throw;
            }
        }

        private SafeFileHandle OpenHome(uint user)
        {
            string root = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.IsPathFullyQualified(root) || root == "/" || Path.GetFullPath(root) != root)
                throw new IOException("Invalid home directory.");

            using var cwd = new SafeFileHandle(-100, ownsHandle: false); // AT_FDCWD
            var parent = Open(cwd, "/", PathOnly | NoFollow | CloseOnExec);
            try
            {
                const UnixFileMode writable = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
                var parts = root.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    var next = Open(parent, parts[i], PathOnly | NoFollow | CloseOnExec);
                    parent.Dispose();
                    parent = next;
                    var entry = Inspect(parent, "") ?? throw new IOException("Missing parent directory.");
                    var mode = (UnixFileMode)entry.Mode;
                    bool isHome = i == parts.Length - 1;
                    // A sticky ancestor such as /tmp may contain a private home, but the home itself
                    // must be owned and writable only by the current user.
                    if ((entry.Mode & 0xf000) != DirectoryType || (entry.User != user && (isHome || entry.User != 0)) ||
                        ((mode & writable) != 0 && (isHome || !mode.HasFlag(UnixFileMode.StickyBit))))
                    {
                        throw new UnauthorizedAccessException("Unsafe home directory path.");
                    }
                }
                return parent;
            }
            catch
            {
                parent.Dispose();
                throw;
            }
        }

        private static bool CheckFile(SafeFileHandle directory, string name, ulong? size = null)
        {
            if (Inspect(directory, name) is not { } entry)
                return false;
            if (entry.User != geteuid() || entry.Mode != (RegularFile | (ushort)PrivateFile) || entry.Links != 1)
                throw new UnauthorizedAccessException("Unsafe key file.");
            if (size != null && entry.Size != size)
                throw new IOException("Invalid key file size.");
            return true;
        }

        private static SafeFileHandle Open(SafeFileHandle directory, string name, int flags, UnixFileMode mode = 0)
        {
            int descriptor = openat(directory, name, flags, mode);
            return descriptor < 0 ? throw Error() : new SafeFileHandle(descriptor, ownsHandle: true);
        }

        // Linux statx has a fixed 256-byte ABI on both supported architectures.
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct Entry
        {
            [FieldOffset(0)] internal uint Mask;
            [FieldOffset(16)] internal uint Links;
            [FieldOffset(20)] internal uint User;
            [FieldOffset(28)] internal ushort Mode;
            [FieldOffset(40)] internal ulong Size;
        }

        private static Entry? Inspect(SafeFileHandle directory, string name)
        {
            const int flags = 0x100 | 0x1000; // AT_SYMLINK_NOFOLLOW | AT_EMPTY_PATH
            const uint fields = 0x20f; // TYPE | MODE | NLINK | UID | SIZE
            if (statx(directory, name, flags, fields, out var entry) != 0)
                return Marshal.GetLastPInvokeError() == Missing ? null : throw Error();
            if ((entry.Mask & fields) != fields)
                throw new IOException("Cannot verify key storage permissions.");
            return entry;
        }

        private static IOException Error() => new($"Cannot access key storage ({Marshal.GetLastPInvokeError()}).");

        [DllImport("libc")] private static extern uint geteuid();
        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern int openat(SafeFileHandle directory, string name, int flags, UnixFileMode mode);
        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern int mkdirat(SafeFileHandle directory, string name, UnixFileMode mode);
        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern int statx(SafeFileHandle directory, string name, int flags, uint fields, out Entry entry);
        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern int renameat(SafeFileHandle source, string from, SafeFileHandle target, string to);
        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern int unlinkat(SafeFileHandle directory, string name, int flags);
    }
}
