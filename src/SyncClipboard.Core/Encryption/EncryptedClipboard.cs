using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.RemoteServer.Adapter;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace SyncClipboard.Core.Encryption;

// One operation uses the mode, current clipboard and ETag from the same GET.
internal sealed class EncryptedClipboard(
    IEncryptedStorageAdapter storage, WorkspaceCipher cipher, StorageSnapshot snapshot, ILogger logger)
{
    // Download retries can run on a new server instance. Keep the original authenticated wire descriptor
    // with the profile, without retaining its account, key, or server.
    private static readonly ConditionalWeakTable<Profile, ProfileDto> Attachments = [];

    internal static bool HasEncryptedAttachment(Profile profile) => Attachments.TryGetValue(profile, out _);

    internal Profile Read()
    {
        if (snapshot.State.Profile is not { } wire || TryOpen(wire) is not { } dto)
            return new TextProfile("");
        var profile = Profile.Create(dto);
        if (wire.HasData)
            Attachments.Add(profile, wire);
        return profile;
    }

    private ProfileDto? TryOpen(ProfileDto wire)
    {
        // Only authenticated ciphertext names may be used to download or retire a stored attachment.
        if (string.IsNullOrEmpty(wire.Text) || wire.HasData &&
            (!Utility.IsValidSHA256(wire.TransferDataHash) || wire.DataName != wire.TransferDataHash + ".sc"))
            return null;

        try
        {
            return cipher.Open(wire);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or CryptographicException or JsonException)
        {
            // Only the current entry is damaged. Its file name cannot authorize cleanup.
            return null;
        }
    }

    internal async Task<string> DownloadAsync(
        Profile profile, string dataPath, IProgress<HttpDownloadProgress>? progress, CancellationToken token)
    {
        if (!Attachments.TryGetValue(profile, out var wire) || wire.DataName == null)
            throw new InvalidDataException("Missing encrypted attachment descriptor.");

        cipher.Open(wire);
        var temporary = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".sc");
        try
        {
            await storage.DownloadFileAsync(wire.DataName, temporary, progress, token);
            return await cipher.DecryptFileAsync(wire, temporary, dataPath, token);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal async Task PublishAsync(
        Profile profile, string persistentDir, IProgress<HttpDownloadProgress>? progress, CancellationToken token)
    {
        if (IEncryptedStorageAdapter.StrongETag(snapshot.Version) is not { } tag)
            throw new InvalidOperationException(Strings.EncryptionStorageUploadNoVersion);

        var previous = snapshot.State.Profile;
        var retired = previous?.DataName != null && TryOpen(previous) != null ? previous.DataName : null;
        var local = await profile.PrepareTransferData(persistentDir, token);
        using var replacement = await cipher.SealAsync(await profile.ToProfileDto(token), local, token, useTransferHashName: true);
        var wire = replacement.Profile;
        wire.SyncedAt ??= DateTimeOffset.Now;
        if (replacement.File is { } file)
            await storage.UploadFileAsync(wire.DataName!, file.Path, progress, token);

        // An SDK retry can report a conflict after a successful PUT. The new attachment may already be live.
        token.ThrowIfCancellationRequested();
        if (!await storage.ReplaceStateAsync(snapshot.State with { Profile = wire }, tag.Tag, token))
            throw new InvalidOperationException(Strings.EncryptionStorageUploadConflict);
        if (retired != wire.DataName)
            await DeleteUnusedAsync(retired, token);
    }

    private async Task DeleteUnusedAsync(string? name, CancellationToken token)
    {
        if (name == null || token.IsCancellationRequested)
            return;
        try
        {
            await storage.DeleteUnusedFileAsync(name, token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Cleanup cannot roll back the conditional write.
            logger.Write($"[PUSH] Unable to remove unused encrypted attachment: {ex.GetType().Name}");
        }
    }
}
