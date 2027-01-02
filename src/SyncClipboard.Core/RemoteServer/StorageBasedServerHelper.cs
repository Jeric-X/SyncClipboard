using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.Utilities;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;

namespace SyncClipboard.Core.RemoteServer;

internal class StorageBasedServerHelper(IServiceProvider sp, IServerAdapter serverAdapter)
{
    private readonly IServerAdapter _serverAdapter = serverAdapter;
    private readonly ILogger _logger = sp.GetRequiredService<ILogger>();
    private readonly ITrayIcon _trayIcon = sp.GetRequiredService<ITrayIcon>();
    private readonly IProfileEnv _profileEnv = sp.GetRequiredService<IProfileEnv>();
    internal ServerEncryption? Encryption { get; } =
        serverAdapter is IEncryptionTarget target && sp.GetService<EncryptionManager>() is { } manager
            ? new ServerEncryption(target, manager) : null;

    private async Task<EncryptedClipboard?> OpenClipboardAsync(CancellationToken token)
    {
        if (_serverAdapter is not IEncryptedStorageAdapter storage)
            return null;
        if (Encryption is null)
            throw new InvalidOperationException("Storage encryption policy is unavailable.");

        StorageSnapshot? snapshot = null;
        var cipher = await Encryption.GetCipherAsync(token, async cancellationToken =>
        {
            snapshot = await storage.ReadStateAsync(cancellationToken);
            return IEncryptedStorageAdapter.ModeOf(snapshot);
        });
        return cipher == null ? null : new EncryptedClipboard(storage, cipher, snapshot!, _logger);
    }

    public event Action? ExceptionOccurred;

    public async void InitializeAsync()
    {
        try
        {
            await _serverAdapter.InitializeAsync();
        }
        catch (Exception ex)
        {
            _logger.Write("StorageBasedServerHelper", $"failed to initialize: {ex.Message}");
        }
    }

    public async Task DownloadProfileDataAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var encrypted = await OpenClipboardAsync(cancellationToken);
        var shouldFillBack = encrypted is null && await IsProfileDtoMetadataIncompleteAsync(profile, cancellationToken);
        var persistentDir = _profileEnv.GetPersistentDir();
        if (await profile.TryLocalize(persistentDir, true, cancellationToken))
        {
            return;
        }

        var dataPath = profile.GetTransferDataSavePath(persistentDir)
            ?? throw new ProfileDataDownloadException("Profile does not support transfer data.");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dataPath))!);
            var transferDataHash = encrypted == null
                ? await DownloadPlainAsync(profile, dataPath, progress, cancellationToken)
                : await encrypted.DownloadAsync(profile, dataPath, progress, cancellationToken);
            await profile.SetAndMoveTransferData(
                persistentDir, new FileHashInfo(dataPath, transferDataHash), cancellationToken);
            if (shouldFillBack)
            {
                await FillBackRemoteProfile(profile, cancellationToken);
            }
            _logger.Write($"[PULL] Downloaded {(encrypted == null ? _logger.Redact(dataPath) : "encrypted profile data")}");
            _trayIcon.SetStatusString(ServerConstants.StatusName, "Running.", false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            const string timeoutMessage = "File download timed out";
            SetErrorStatus(timeoutMessage);
            throw new ProfileDataDownloadException(timeoutMessage);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            SetErrorStatus("Failed to download profile data", ex);
            throw new ProfileDataDownloadException("Failed to download profile data", ex);
        }
    }

    private async Task<string> DownloadPlainAsync(
        Profile profile, string dataPath, IProgress<HttpDownloadProgress>? progress, CancellationToken token)
    {
        if (EncryptedClipboard.HasEncryptedAttachment(profile))
            throw new InvalidDataException("Attachment does not match the active encryption mode.");
        await _serverAdapter.DownloadFileAsync(Path.GetFileName(dataPath), dataPath, progress, token);
        return await Utility.VerifyFileSHA256(dataPath, profile.TransferDataHash, token);
    }

    private static async Task<bool> IsProfileDtoMetadataIncompleteAsync(
        Profile profile,
        CancellationToken cancellationToken)
    {
        return string.IsNullOrEmpty(await profile.GetHash(cancellationToken)) ||
            !profile.HasKnownSize ||
            !Utility.IsValidSHA256(profile.TransferDataHash);
    }

    private async Task FillBackRemoteProfile(
        Profile downloadedProfile,
        CancellationToken cancellationToken)
    {
        if (_serverAdapter is not IStorageBasedServerAdapter storageBasedServerAdapter)
        {
            return;
        }

        try
        {
            var downloadedProfileDto = await downloadedProfile.ToProfileDto(cancellationToken);
            if (string.IsNullOrEmpty(downloadedProfileDto.Hash))
            {
                return;
            }

            var currentSnapshot = await storageBasedServerAdapter.GetProfileSnapshotAsync(cancellationToken);
            if (currentSnapshot is null ||
                !ShouldFillBack(downloadedProfileDto, currentSnapshot.Profile))
            {
                _logger.Write("[PULL] Remote profile does not meet metadata fill-back preconditions, skipped metadata update.");
                return;
            }

            var updatedProfile = currentSnapshot.Profile with
            {
                Hash = downloadedProfileDto.Hash,
                Size = downloadedProfileDto.Size,
                TransferDataHash = downloadedProfileDto.TransferDataHash,
            };
            if (string.IsNullOrWhiteSpace(currentSnapshot.Version))
            {
                await _serverAdapter.SetProfileAsync(updatedProfile, cancellationToken);
                _logger.Write($"[PULL] Filled back remote profile metadata without version precondition: {downloadedProfileDto.Hash}");
                return;
            }

            var updated = await storageBasedServerAdapter.TrySetProfileAsync(
                updatedProfile,
                currentSnapshot.Version,
                cancellationToken);
            if (!updated)
            {
                _logger.Write("[PULL] Remote profile changed during hash backfill, skipped metadata update.");
                return;
            }

            _logger.Write($"[PULL] Filled back remote profile metadata: {downloadedProfileDto.Hash}");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Write($"[PULL] Failed to backfill remote profile hash: {ex}");
        }
    }

    private static bool ShouldFillBack(ProfileDto downloadedProfile, ProfileDto currentProfile)
    {
        if (!string.IsNullOrEmpty(currentProfile.Hash) &&
            currentProfile.Size is not null &&
            Utility.IsValidSHA256(currentProfile.TransferDataHash))
        {
            return false;
        }

        if (!MatchesKnownProfileMetadata(downloadedProfile, currentProfile))
        {
            return false;
        }

        if (!MatchesProfileIdentity(downloadedProfile, currentProfile))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesKnownProfileMetadata(ProfileDto downloadedProfile, ProfileDto currentProfile)
    {
        if (!string.IsNullOrEmpty(currentProfile.Hash))
        {
            if (!string.Equals(currentProfile.Hash, downloadedProfile.Hash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (currentProfile.Size is not null)
        {
            if (currentProfile.Size != downloadedProfile.Size)
            {
                return false;
            }
        }

        if (Utility.IsValidSHA256(currentProfile.TransferDataHash) &&
            !Utility.SHA256Same(currentProfile.TransferDataHash, downloadedProfile.TransferDataHash))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesProfileIdentity(ProfileDto downloadedProfile, ProfileDto currentProfile)
    {
        if (currentProfile.Type != downloadedProfile.Type)
        {
            if (currentProfile.Type != ProfileType.File)
            {
                return false;
            }

            if (downloadedProfile.Type != ProfileType.Image)
            {
                return false;
            }
        }

        if (!string.Equals(currentProfile.Text, downloadedProfile.Text, StringComparison.Ordinal))
        {
            return false;
        }

        if (currentProfile.HasData != downloadedProfile.HasData)
        {
            return false;
        }

        if (!string.Equals(currentProfile.DataName, downloadedProfile.DataName, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    public void SetErrorStatus(string message, Exception? innerException = null)
    {
        var statusMessage = $"Server Error: {message}";
        if (innerException != null)
        {
            statusMessage = $"{message}\n{innerException.GetType()}: {innerException.Message}";
        }
        _logger.Write(statusMessage);
        _trayIcon.SetStatusString(ServerConstants.StatusName, statusMessage);
    }

    [DoesNotReturn]
    public void ThrowServerException(string message, Exception? innerException = null)
    {
        if (innerException?.GetBaseException() is EncryptionSyncException blocked)
        {
            _trayIcon.SetStatusString(ServerConstants.StatusName, blocked.Message, true);
            throw new RemoteServerException(blocked.Message, blocked);
        }
        SetErrorStatus(message, innerException);
        ExceptionOccurred?.Invoke();
        throw new RemoteServerException(message, innerException);
    }

    public async Task<Profile> GetProfileAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var encrypted = await OpenClipboardAsync(cancellationToken);
            var profile = encrypted?.Read() ?? await ReadLegacyProfileAsync(cancellationToken);
            _trayIcon.SetStatusString(ServerConstants.StatusName, "Running.", false);
            return profile;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ThrowServerException("Failed to get remote profile", ex);
            return null!;
        }
    }

    private async Task<Profile> ReadLegacyProfileAsync(CancellationToken cancellationToken)
    {
        try
        {
            var profileDto = await _serverAdapter.GetProfileAsync(cancellationToken);
            if (profileDto is null)
            {
                return new TextProfile("");
            }
            return Profile.Create(profileDto);
        }
        catch (Exception ex) when (
            ex is JsonException ||
            ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound } ||
            ex is ArgumentException)
        {
            return new TextProfile("");
        }
    }

    public async Task SetProfileAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var encrypted = await OpenClipboardAsync(cancellationToken);
            if (encrypted is null)
            {
                await _serverAdapter.CleanupTempFilesAsync(cancellationToken);
                await UploadProfileDataAsync(profile, progress, cancellationToken);
                var profileDto = await profile.ToProfileDto(cancellationToken);
                await _serverAdapter.SetProfileAsync(profileDto, cancellationToken);
            }
            else
            {
                await encrypted.PublishAsync(profile, _profileEnv.GetPersistentDir(), progress, cancellationToken);
            }

            _logger.Write("[PUSH] Profile metadata updated.");
            _trayIcon.SetStatusString(ServerConstants.StatusName, "Running.", false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ThrowServerException("Failed to set remote profile", ex);
        }
    }

    private async Task UploadProfileDataAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var localData = await profile.PrepareDataWithCache(cancellationToken);
        if (localData is null)
        {
            return;
        }

        try
        {
            var localDataPath = localData.Path;
            if (!File.Exists(localDataPath))
            {
                throw new FileNotFoundException($"Local data file not found: {localDataPath}");
            }

            var fileName = Path.GetFileName(localDataPath);
            await _serverAdapter.UploadFileAsync(fileName, localDataPath, progress, cancellationToken);
            // Only the upload entry point has the clipboard exclusion flags.
            _logger.Write($"[PUSH] Upload completed for {LoggerExtensions.MaskPath(localDataPath)}");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ThrowServerException("Failed to upload profile data", ex);
        }
    }

    public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _serverAdapter.TestConnectionAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Write($"Warning: Connection test failed: {ex.Message}");
            return false;
        }
    }
}
