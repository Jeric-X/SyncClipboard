using SyncClipboard.Server.Core.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Core.Encryption;

internal sealed record SealedProfile(ProfileDto Profile, FileHashInfo? File, DirectoryInfo? Directory) : IDisposable
{
    public void Dispose() => Directory?.Delete(true);
}

/// <summary>One unlocked key generation. No original hash or local path is part of the wire identity.</summary>
internal sealed class WorkspaceCipher : IDisposable
{
    private sealed record EncryptedContent(string Hash, string Text, string? DataName, string? TransferDataHash);

    private readonly Lock _gate = new();
    private readonly byte[] _identity;
    private readonly byte[] _content;
    private readonly byte[] _attachment;
    private bool _disposed;
    internal EncryptionMode Mode { get; }

    internal static byte[] DeriveRoot(string password, EncryptionMode mode) => Sodium.Derive(password, SaltBytes(mode));

    private static byte[] SaltBytes(EncryptionMode mode) => EncryptionMode.IsValidSalt(mode.Salt)
        ? Convert.FromBase64String(mode.Salt!) : throw new InvalidDataException("Invalid encryption salt.");

    internal WorkspaceCipher(EncryptionMode mode, byte[] key)
    {
        if (key.Length != 32 || mode.Version != 1 || !mode.Enabled || mode.Pending)
            throw new InvalidDataException("Unsupported encryption settings.");
        Mode = mode;
        var salt = SaltBytes(mode);
        _identity = Derive("identity");
        _content = Derive("content");
        _attachment = Derive("attachment");

        byte[] Derive(string purpose) =>
            HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, salt, Encoding.UTF8.GetBytes("SyncClipboard/v1/" + purpose));
    }

    internal static WorkspaceCipher Verify(EncryptionMode mode, byte[] bytes)
    {
        var cipher = new WorkspaceCipher(mode, bytes);
        try
        {
            cipher.VerifyCheck();
            return cipher;
        }
        catch
        {
            cipher.Dispose();
            throw;
        }
    }

    private static byte[] Context(string purpose, ProfileType type, string id) =>
        Encoding.UTF8.GetBytes($"SyncClipboard/v1/{purpose}/{type}/{id}");

    // Bind the storage object name before it can be used to download or retire an attachment.
    private static byte[] ContentContext(ProfileDto wire) => Encoding.UTF8.GetBytes(FormattableString.Invariant(
        $"SyncClipboard/v1/content/{wire.Type}/{wire.Hash}/{(wire.HasData ? 1 : 0)}/{wire.Size}/{wire.DataName}"));

    private string Seal<T>(byte[] context, T value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return Sodium.Seal(_content, data, context);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private T Open<T>(byte[] context, string value)
    {
        byte[] data;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            data = Sodium.Open(_content, value, context);
        }
        try
        {
            return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("Missing encrypted value.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    internal string CreateCheck() => Seal(Context("check", ProfileType.None, string.Empty), EncryptionMode.CheckValue);

    internal void VerifyCheck()
    {
        if (Mode.Check is null || Open<string>(Context("check", ProfileType.None, string.Empty), Mode.Check) != EncryptionMode.CheckValue)
            throw new CryptographicException("Invalid encryption password.");
    }

    internal string RemoteHash(string localHash)
    {
        var bytes = Convert.FromHexString(Utility.NormalizeRequiredSHA256(localHash));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Convert.ToHexString(HMACSHA256.HashData(_identity, bytes));
        }
    }

    internal string RemoteId(string profileId)
    {
        if (!Profile.ParseProfileId(profileId, out var type, out var hash))
            throw new InvalidDataException("Invalid local record ID.");
        return Profile.GetProfileId(type, RemoteHash(hash));
    }

    internal HistoryRecordUpdateDto Attributes(ProfileType type, string id, HistoryRecordUpdateDto source, bool encrypt)
    {
        string? title = source.Title;
        string[]? tags = source.Tags;
        if (!string.IsNullOrEmpty(title))
        {
            var context = Context("title", type, id);
            title = encrypt
                ? Seal(context, HistoryTitles.Normalize(title))
                : HistoryTitles.Normalize(Open<string>(context, title));
        }
        if (tags is { Length: > 0 })
        {
            var context = Context("tags", type, id);
            if (encrypt)
                tags = [Seal(context, HistoryTags.Normalize(tags))];
            else if (tags.Length == 1)
                tags = HistoryTags.Normalize(Open<string[]>(context, tags[0]));
            else
                throw new InvalidDataException("Invalid encrypted tag set.");
        }
        return new HistoryRecordUpdateDto
        {
            Title = title,
            Tags = tags,
            LastAccessed = source.LastAccessed,
            LastModified = source.LastModified,
            Pinned = source.Pinned,
            Starred = source.Starred,
            IsDelete = source.IsDelete,
            Version = source.Version
        };
    }

    internal async Task<SealedProfile> SealAsync(
        ProfileDto profile, FileHashInfo? file, CancellationToken token, bool useTransferHashName = false)
    {
        token.ThrowIfCancellationRequested();
        var id = RemoteHash(profile.Hash);
        if (profile.HasData != (file != null))
            throw new InvalidDataException("Missing or unexpected transfer data.");
        DirectoryInfo? directory = null;
        try
        {
            FileHashInfo? encrypted = null;
            if (file is not null)
            {
                directory = Directory.CreateTempSubdirectory("syncclipboard-");
                var path = Path.Combine(directory.FullName, id + ".sc");
                var (plainHash, cipherHash) = await TransformAsync(true, profile.Type, id, file.Path, path, token);
                if (!Utility.SHA256Same(plainHash, file.Hash))
                    throw new InvalidDataException("File changed during encryption.");
                encrypted = new FileHashInfo(path, cipherHash);
                profile = profile with { TransferDataHash = plainHash, DataName = Path.GetFileName(file.Path) };
            }
            Validate(profile);
            var content = new EncryptedContent(profile.Hash, profile.Text, profile.DataName, profile.TransferDataHash);
            var wire = new ProfileDto
            {
                Type = profile.Type,
                Hash = id,
                HasData = profile.HasData,
                Size = profile.Size,
                DataName = encrypted is null ? null : (useTransferHashName ? encrypted.Hash : id) + ".sc",
                TransferDataHash = encrypted?.Hash,
                SyncedAt = profile.SyncedAt
            };
            wire.Text = Seal(ContentContext(wire), content);
            return new SealedProfile(wire, encrypted, directory);
        }
        catch
        {
            directory?.Delete(true);
            throw;
        }
    }

    private static void Validate(ProfileDto profile)
    {
        if (!Utility.IsValidSHA256(profile.Hash) || profile.Size < 0 || profile.Text is null)
            throw new InvalidDataException("Invalid profile metadata.");

        var expected = profile switch
        {
            { HasData: true } => AttachmentIdentity(profile),
            { Type: ProfileType.Text, DataName: null, TransferDataHash: null } =>
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.Text))),
            _ => throw new InvalidDataException("Unexpected inline metadata.")
        };
        if (expected is not null && !Utility.SHA256Same(expected, profile.Hash))
            throw new InvalidDataException("Invalid original profile identity.");
    }

    private static string? AttachmentIdentity(ProfileDto profile)
    {
        if (!Utility.IsValidSHA256(profile.TransferDataHash))
            throw new InvalidDataException("Invalid transfer metadata.");

        // The name contributes to the file identity. Only the destination file system decides if it can be saved.
        return profile.Type switch
        {
            ProfileType.Text => profile.TransferDataHash,
            ProfileType.File or ProfileType.Image when profile.Text == profile.DataName =>
                FileProfile.CombineHash(profile.Text, profile.TransferDataHash),
            ProfileType.Group => null, // Verified from extracted entries by GroupProfile.
            _ => throw new InvalidDataException("Invalid profile type or name.")
        };
    }

    internal ProfileDto Open(ProfileDto wire)
    {
        var content = Open<EncryptedContent>(ContentContext(wire), wire.Text);
        var profile = wire with
        {
            Hash = content.Hash,
            Text = content.Text,
            DataName = content.DataName,
            TransferDataHash = content.TransferDataHash
        };
        Validate(profile);
        if (RemoteHash(profile.Hash) != wire.Hash || !AttachmentMatches(wire))
            throw new InvalidDataException("Encrypted profile mismatch.");
        return profile;
    }

    private static bool AttachmentMatches(ProfileDto wire)
    {
        if (!wire.HasData)
            return wire is { DataName: null, TransferDataHash: null };

        // History pages omit the digest. The download response supplies it in a header.
        if (wire.TransferDataHash is null)
            return wire.DataName == wire.Hash + ".sc";
        return Utility.IsValidSHA256(wire.TransferDataHash)
            && (wire.DataName == wire.Hash + ".sc" || wire.DataName == wire.TransferDataHash + ".sc");
    }

    private async Task<(string Plain, string Cipher)> TransformAsync(
        bool encrypt, ProfileType type, string id, string source, string destination, CancellationToken token)
    {
        byte[] key;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            key = _attachment.ToArray();
        }
        try
        {
            return await Sodium.TransformAsync(encrypt, key, Context("attachment", type, id), source, destination, token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal async Task<string> DecryptFileAsync(
        ProfileDto wire, string encryptedPath, string destination, CancellationToken token)
    {
        var profile = Open(wire);
        if (!profile.HasData || wire.TransferDataHash is null)
            throw new InvalidDataException("Missing encrypted attachment digest.");
        var pending = Path.Combine(Path.GetDirectoryName(destination)!, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            var (plainHash, cipherHash) = await TransformAsync(false, wire.Type, wire.Hash, encryptedPath, pending, token);
            if (!Utility.SHA256Same(cipherHash, wire.TransferDataHash) || !Utility.SHA256Same(plainHash, profile.TransferDataHash))
                throw new InvalidDataException("Attachment digest mismatch.");
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                File.Move(pending, destination, true);
            }
            return plainHash;
        }
        finally
        {
            File.Delete(pending);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CryptographicOperations.ZeroMemory(_identity);
            CryptographicOperations.ZeroMemory(_content);
            CryptographicOperations.ZeroMemory(_attachment);
        }
    }
}
