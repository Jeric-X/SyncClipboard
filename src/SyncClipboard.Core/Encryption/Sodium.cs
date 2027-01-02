using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SyncClipboard.Core.Encryption;

// Keep native interop confined to the primitives used by version 1. All unsigned
// long long arguments in libsodium are 64-bit, including on Windows.
internal static class Sodium
{
    private const string Library = "libsodium";
    private const int NonceSize = 24;
    private const int TagSize = 16;
    private const int MessageOverhead = NonceSize + TagSize;
    private const int BlockSize = 64 * 1024;
    private const int StreamOverhead = 17;
    private const byte Final = 3;

    static Sodium()
    {
        if (sodium_init() < 0)
            throw new CryptographicException("Could not initialize libsodium.");
    }

    internal static byte[] Derive(string password, byte[] salt)
    {
        if (salt.Length != 16)
            throw new InvalidDataException("Invalid encryption salt.");
        var input = Encoding.UTF8.GetBytes(password);
        var key = new byte[32];
        try
        {
            // v1: Argon2id 1.3, opslimit 3, 64 MiB. Remote input cannot raise these limits.
            if (crypto_pwhash(key, 32, input, (ulong)input.Length, salt, 3, 64 * 1024 * 1024, 2) != 0)
                throw new CryptographicException("Unable to derive encryption key.");
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    internal static string Seal(byte[] key, byte[] data, byte[] context)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[data.Length + TagSize];
        if (crypto_aead_xchacha20poly1305_ietf_encrypt(cipher, out _, data, (ulong)data.Length,
            context, (ulong)context.Length, 0, nonce, key) != 0)
            throw new CryptographicException();
        return EncryptionMode.MessagePrefix + Convert.ToBase64String([.. nonce, .. cipher]);
    }

    internal static byte[] Open(byte[] key, string message, byte[] context)
    {
        if (!message.StartsWith(EncryptionMode.MessagePrefix, StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported encrypted message.");
        var bytes = Convert.FromBase64String(message[EncryptionMode.MessagePrefix.Length..]);
        if (bytes.Length < MessageOverhead)
            throw new InvalidDataException("Truncated encrypted message.");
        var data = new byte[bytes.Length - MessageOverhead];
        var cipher = bytes[NonceSize..];
        if (crypto_aead_xchacha20poly1305_ietf_decrypt(data, out _, 0, cipher, (ulong)cipher.Length,
            context, (ulong)context.Length, bytes[..NonceSize], key) != 0)
            throw new CryptographicException("Message authentication failed.");
        return data;
    }

    // A short block (possibly empty) always terminates the stream. A full block never does.
    // This also distinguishes truncation on a block boundary from the end of the file.
    internal static async Task<(string Plain, string Cipher)> TransformAsync(
        bool encrypt, byte[] key, byte[] context, string source, string destination, CancellationToken token)
    {
        var state = new byte[checked((int)crypto_secretstream_xchacha20poly1305_statebytes())];
        var plain = new byte[BlockSize];
        var cipher = new byte[BlockSize + StreamOverhead];
        var header = new byte[NonceSize];
        using var plainHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var cipherHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BlockSize, true);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var output = new FileStream(destination, options);
            if (encrypt)
            {
                if (crypto_secretstream_xchacha20poly1305_init_push(state, header, key) != 0)
                    throw new CryptographicException();
                await output.WriteAsync(header, token);
            }
            else
            {
                await input.ReadExactlyAsync(header, token);
                if (crypto_secretstream_xchacha20poly1305_init_pull(state, header, key) != 0)
                    throw new CryptographicException();
            }

            cipherHash.AppendData(header);
            var buffer = encrypt ? plain : cipher;
            while (true)
            {
                var count = await input.ReadAtLeastAsync(buffer, buffer.Length, false, token);
                byte tag = count == buffer.Length ? (byte)0 : Final;
                var size = encrypt ? count : count - StreamOverhead;
                if (encrypt)
                {
                    if (crypto_secretstream_xchacha20poly1305_push(state, cipher, out _, plain, (ulong)size,
                        context, (ulong)context.Length, tag) != 0)
                        throw new CryptographicException();
                }
                else if (size < 0 || crypto_secretstream_xchacha20poly1305_pull(state, plain, out _, out var actual,
                    cipher, (ulong)count, context, (ulong)context.Length) != 0 || actual != tag)
                {
                    throw new CryptographicException("Attachment authentication failed.");
                }
                plainHash.AppendData(plain, 0, size);
                cipherHash.AppendData(cipher, 0, size + StreamOverhead);
                var chunk = encrypt ? cipher.AsMemory(0, size + StreamOverhead) : plain.AsMemory(0, size);
                await output.WriteAsync(chunk, token);
                if (tag == Final)
                    return (Convert.ToHexString(plainHash.GetHashAndReset()), Convert.ToHexString(cipherHash.GetHashAndReset()));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(state);
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sodium_init();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_pwhash([Out] byte[] output, ulong length, byte[] password,
        ulong passwordLength, byte[] salt, ulong ops, nuint memory, int algorithm);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_aead_xchacha20poly1305_ietf_encrypt([Out] byte[] cipher, out ulong length,
        byte[] plain, ulong plainLength, byte[] aad, ulong aadLength, nint secret, byte[] nonce, byte[] key);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_aead_xchacha20poly1305_ietf_decrypt([Out] byte[] plain, out ulong length,
        nint secret, byte[] cipher, ulong cipherLength, byte[] aad, ulong aadLength, byte[] nonce, byte[] key);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint crypto_secretstream_xchacha20poly1305_statebytes();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_secretstream_xchacha20poly1305_init_push([Out] byte[] state, [Out] byte[] header, byte[] key);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_secretstream_xchacha20poly1305_init_pull([Out] byte[] state, byte[] header, byte[] key);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_secretstream_xchacha20poly1305_push([In, Out] byte[] state, [Out] byte[] cipher,
        out ulong length, byte[] plain, ulong plainLength, byte[] aad, ulong aadLength, byte tag);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_secretstream_xchacha20poly1305_pull([In, Out] byte[] state, [Out] byte[] plain,
        out ulong length, out byte tag, byte[] cipher, ulong cipherLength, byte[] aad, ulong aadLength);
}
