using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Server.Core.Models;

// The server checks the wire format. Only clients can authenticate the ciphertext.
internal static class EncryptedPayload
{
    internal static bool IsCiphertext(string? value) =>
        value is not null && value.StartsWith(EncryptionMode.MessagePrefix, StringComparison.Ordinal)
        && System.Buffers.Text.Base64.IsValid(value.AsSpan(EncryptionMode.MessagePrefix.Length), out var length) && length >= 40
        && !value.AsSpan(EncryptionMode.MessagePrefix.Length).ContainsAny(" \n\r\t");

    internal static bool IsValidId(ProfileType type, string hash) =>
        type is ProfileType.Text or ProfileType.Image or ProfileType.File or ProfileType.Group
        && Utility.IsValidSHA256(hash) && !hash.Any(char.IsAsciiLetterLower);

    internal static void ValidateUpload(HistoryRecordDto record, bool hasStream, string? transferHash)
    {
        if (!IsValidId(record.Type, record.Hash) || record.Size < 0 || !IsCiphertext(record.Text))
            throw new ArgumentException("Invalid encrypted record.");

        if (record.HasData != hasStream || (hasStream ? !Utility.IsValidSHA256(transferHash) : record.Type != ProfileType.Text))
            throw new ArgumentException("Invalid encrypted attachment or missing transfer data hash.");
    }

    internal static void ValidateMetadata(string[]? tags, string? title)
    {
        if (!string.IsNullOrEmpty(title) && !IsCiphertext(title))
            throw new ArgumentException("Invalid encrypted title.");
        if (tags is { Length: > 1 } || (tags is [var value] && !IsCiphertext(value)))
            throw new ArgumentException("Invalid encrypted tags.");
    }
}
