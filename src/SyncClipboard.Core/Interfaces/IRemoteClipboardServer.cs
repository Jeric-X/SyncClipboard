using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;

namespace SyncClipboard.Core.Interfaces;

public interface IRemoteClipboardServer : IDisposable
{
    internal ServerEncryption? Encryption => null;

    Task<Profile> GetProfileAsync(CancellationToken cancellationToken = default);
    Task SetProfileAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default);
    Task DownloadProfileDataAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default);
    event EventHandler<ProfileChangedEventArgs> RemoteProfileChanged;
    event EventHandler<PollStatusEventArgs> PollStatusEvent;
    void OnSyncConfigChanged(SyncConfig syncConfig);
}