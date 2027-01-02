using System.Runtime.InteropServices;

namespace SyncClipboard.Core.Encryption;

internal sealed partial class DesktopKeyStore
{
    private static class Keychain
    {
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const int NotFound = -25300;
        private const int Duplicate = -25299;

        public static byte[]? Read(string id)
        {
            using var query = Query(id);
            query.Set("kSecReturnData", Constant(CoreLibrary, "kCFBooleanTrue"));
            var status = SecItemCopyMatching(query.Handle, out var data);
            if (status == NotFound)
                return null;
            Check(status);
            try
            {
                if (CFDataGetLength(data) != KeySize)
                    return null;
                byte[] key = new byte[KeySize];
                Marshal.Copy(CFDataGetBytePtr(data), key, 0, KeySize);
                return key;
            }
            finally
            {
                CFRelease(data);
            }
        }

        public static void Save(string id, byte[] key)
        {
            using var query = Query(id);
            using var changes = new Attributes();
            var data = changes.Own(CFDataCreate(0, key, key.Length));
            changes.Set("kSecValueData", data);
            query.Set("kSecValueData", data);
            int status = SecItemAdd(query.Handle, 0);
            if (status == Duplicate)
            {
                using var existing = Query(id);
                status = SecItemUpdate(existing.Handle, changes.Handle);
            }
            Check(status);
        }

        public static void Delete(string id)
        {
            using var query = Query(id);
            int status = SecItemDelete(query.Handle);
            if (status != NotFound)
                Check(status);
        }

        private static Attributes Query(string id)
        {
            var attributes = new Attributes();
            try
            {
                attributes.Set("kSecClass", Constant(SecurityLibrary, "kSecClassGenericPassword"));
                attributes.SetString("kSecAttrService", "SyncClipboard.E2EE");
                attributes.SetString("kSecAttrAccount", id);
                return attributes;
            }
            catch
            {
                attributes.Dispose();
                throw;
            }
        }

        private static void Check(int status)
        {
            if (status != 0)
                throw new IOException($"Keychain error ({status}).");
        }

        private static readonly nint SecurityLibrary = NativeLibrary.Load(Security);
        private static readonly nint CoreLibrary = NativeLibrary.Load(Core);
        private static nint Constant(nint library, string symbol) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, symbol));

        // The dictionary uses borrowed pointers. Retain its dynamically allocated values until the query finishes.
        private sealed class Attributes : IDisposable
        {
            private readonly List<nint> _owned = [];
            public nint Handle { get; } = CFDictionaryCreateMutable(0, 0, 0, 0);

            public nint Own(nint value)
            {
                if (value == 0)
                    throw new OutOfMemoryException();
                _owned.Add(value);
                return value;
            }

            public void Set(string name, nint value) => CFDictionarySetValue(Handle, Constant(SecurityLibrary, name), value);
            public void SetString(string name, string value) => Set(name, Own(CFStringCreateWithCString(0, value, 0x08000100)));

            public void Dispose()
            {
                CFRelease(Handle);
                foreach (var value in _owned)
                    CFRelease(value);
            }
        }

        [DllImport(Security)] private static extern int SecItemCopyMatching(nint query, out nint result);
        [DllImport(Security)] private static extern int SecItemAdd(nint attributes, nint result);
        [DllImport(Security)] private static extern int SecItemUpdate(nint query, nint changes);
        [DllImport(Security)] private static extern int SecItemDelete(nint query);
        [DllImport(Core)] private static extern nint CFDictionaryCreateMutable(nint allocator, nint count, nint keys, nint values);
        [DllImport(Core)] private static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);
        [DllImport(Core, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
        [DllImport(Core)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
        [DllImport(Core)] private static extern nint CFDataGetLength(nint data);
        [DllImport(Core)] private static extern nint CFDataGetBytePtr(nint data);
        [DllImport(Core)] private static extern void CFRelease(nint value);
    }
}
