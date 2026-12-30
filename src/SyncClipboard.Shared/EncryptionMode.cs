using System.Text.Json.Serialization;

namespace SyncClipboard.Shared;

/// <summary>Public parameters of one sync destination. Check is an authenticated, non-secret marker.</summary>
public sealed record EncryptionMode(
    [property: JsonRequired] bool Enabled = false,
    string? Check = null, int Version = 1, bool Pending = false, string? Salt = null)
{
    // Check format is validated separately so clients can diagnose a damaged verifier.
    public bool HasValidParameters() => Version == 1 && (Check == null ? Salt == null : Enabled && IsValidSalt(Salt));

    public const string MessagePrefix = "sc1.";
    public const string CheckValue = "SyncClipboard";
    // XChaCha20 nonce, authentication tag, and the quoted ASCII marker.
    private static readonly int CheckSize = 24 + 16 + 2 + CheckValue.Length;

    public static bool IsValidCheck(string? check) =>
        check != null && check.StartsWith(MessagePrefix, StringComparison.Ordinal)
        && IsCanonicalBase64(check.AsSpan(MessagePrefix.Length), CheckSize);

    public static bool IsValidSalt(string? salt) => IsCanonicalBase64(salt, 16);

    private static bool IsCanonicalBase64(ReadOnlySpan<char> value, int size)
    {
        Span<byte> bytes = stackalloc byte[size];
        return value.Length == (size + 2) / 3 * 4 && Convert.TryFromBase64Chars(value, bytes, out var length)
            && length == size && value.SequenceEqual(Convert.ToBase64String(bytes));
    }

    public const string EncryptedHeader = "X-SyncClipboard-Encrypted";
}
