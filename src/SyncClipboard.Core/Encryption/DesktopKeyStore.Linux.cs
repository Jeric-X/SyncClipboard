using System.Runtime.InteropServices;

namespace SyncClipboard.Core.Encryption;

internal sealed partial class DesktopKeyStore
{
    // libsecret >= 0.19.0. Use its binary API so the key is never converted to a string.
    private static class SecretService
    {
        private const string Secret = "libsecret-1.so.0";
        private const string GLib = "libglib-2.0.so.0";
        private const int SearchAll = 2;
        private const int SearchUnlock = 4;
        private static readonly nint GLibLibrary = NativeLibrary.Load(GLib);
        private static readonly nint UnrefObject =
            NativeLibrary.GetExport(NativeLibrary.Load("libgobject-2.0.so.0"), "g_object_unref");

        public static byte[]? Read(string id)
        {
            using var attributes = new Attributes(id);
            var value = secret_password_lookupv_binary_sync(0, attributes.Handle, 0, out var error);
            Check(error);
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
                Check(error);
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
            Check(error);
            // Clear only removes unlocked items. Check for leftovers without prompting again.
            if (removed == 0 || HasMatches(attributes.Handle, SearchAll))
                throw new IOException("Could not remove encryption key.");
        }

        private static bool HasMatches(nint attributes, int flags)
        {
            var items = secret_password_searchv_sync(0, attributes, flags, 0, out var error);
            Check(error);
            if (items == 0)
                return false;
            g_list_free_full(items, UnrefObject);
            return true;
        }

        private static void Check(nint error)
        {
            if (error != 0)
            {
                g_error_free(error);
                throw new IOException("Secret Service is unavailable.");
            }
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
        [DllImport(GLib)] private static extern void g_error_free(nint error);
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
}
