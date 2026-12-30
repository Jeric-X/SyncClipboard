using SyncClipboard.Core.Encryption;

namespace SyncClipboard.Core.RemoteServer.Adapter;

internal interface IEncryptionTarget
{
    void ClearModeCache() { }
    bool RequireEndToEndEncryption { get; }
    bool IsStorage { get; }
    Task<EncryptionMode> ReadModeAsync(CancellationToken token);
    Task<EncryptionChangeResult> InitializeModeAsync(EncryptionMode mode, CancellationToken token);
}
