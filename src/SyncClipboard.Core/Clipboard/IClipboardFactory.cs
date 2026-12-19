using SyncClipboard.Core.Models;

namespace SyncClipboard.Core.Clipboard;

public interface IClipboardFactory
{
    Task<ClipboardMetaInfomation> GetMetaInfomation(CancellationToken ctk);

    /// <summary>Reads a change notification, returning null if a failed read is superseded by a newer notification.</summary>
    Task<ClipboardMetaInfomation?> GetMetaInfomation(ClipboardChangeToken changeToken, CancellationToken ctk);

    Task<Profile> CreateProfileFromMeta(ClipboardMetaInfomation metaInfomation, CancellationToken ctk);
    Task<Profile> CreateProfileFromMeta(ClipboardMetaInfomation metaInfomation, bool contentControl, CancellationToken ctk);

    /// <summary>Set waitForFormats to false when an empty clipboard is a valid snapshot.</summary>
    Task<Profile> CreateProfileFromLocal(CancellationToken ctk, bool waitForFormats = true);

    void SetClipboardOwner(ClipboardMetaInfomation meta);
}
