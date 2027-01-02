using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Core.Utilities.History;

namespace SyncClipboard.Core.RemoteServer;

public sealed class OfficialEventDrivenServer : IRemoteClipboardServer, IOfficialSyncServer
{
    ServerEncryption? IRemoteClipboardServer.Encryption => _serverHelper.Encryption;
    private readonly StorageBasedServerHelper _serverHelper;
    private readonly TestAliveHelper _testAliveHelper;
    private readonly IOfficialServerAdapter _serverAdapter;
    private readonly ITrayIcon _trayIcon;
    private readonly ILogger _logger;
    private readonly HistoryTransferQueue _historyTransferQueue;
    private readonly SingletonTask _singletonQueryTask = new SingletonTask();
    private bool _disconnected = true;

    public event Action<HistoryRecordDto>? HistoryChanged;

    public OfficialEventDrivenServer(IServiceProvider sp, IOfficialServerAdapter serverAdapter)
    {
        _serverHelper = new StorageBasedServerHelper(sp, serverAdapter);
        _serverAdapter = serverAdapter;
        if (_serverHelper.Encryption is { } encryption)
            encryption.SyncChanged += OnSyncChanged;
        if (serverAdapter is OfficialAdapter official)
            official.EncryptionChanged += OnEncryptionChanged;
        _logger = sp.GetRequiredService<ILogger>();
        _trayIcon = sp.GetRequiredService<ITrayIcon>();
        _historyTransferQueue = sp.GetRequiredService<HistoryTransferQueue>();
        _testAliveHelper = new TestAliveHelper(TestConnectionAsync);
        _testAliveHelper.TestSuccessed += OnTestAliveSuccessed;
        _serverHelper.ExceptionOccurred += OnServerHelperExceptionOccurred;
        _serverAdapter.ServerDisconnected += ServerDisconnected;
        _serverAdapter.ServerConnected += ServerConnected;

        if (_serverAdapter is IOfficialSyncServer historySyncServer)
        {
            historySyncServer.HistoryChanged += OnHistoryChanged;
        }
    }

    private void ServerConnected()
    {
        PollStatusEventImpl?.Invoke(this, new PollStatusEventArgs
        {
            Status = PollStatus.Resumed,
            Message = "Network connection restored, resumed"
        });
        _disconnected = false;
        _trayIcon.SetStatusString(ServerConstants.StatusName, "Running.", false);
        _ = _singletonQueryTask.Run(QueryOnce);
    }

    private async Task QueryOnce(CancellationToken cancellationToken)
    {
        try
        {
            var profile = await GetProfileAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            RemoteProfileChangedImpl?.Invoke(this, new ProfileChangedEventArgs
            {
                NewProfile = profile
            });
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex.GetBaseException() is EncryptionSyncException blocked)
        {
            // Stay subscribed to EncryptionChanged instead of reconnecting a healthy hub.
            PollStatusEventImpl?.Invoke(this, new PollStatusEventArgs
            {
                Status = PollStatus.EncryptionRequired,
                Message = blocked.Message,
                Exception = blocked
            });
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            SetErrorStatus("Get remote clipboard failed", ex);
        }
    }

    private void SetErrorStatus(string message, Exception? ex = null)
    {
        _disconnected = true;
        _serverHelper.SetErrorStatus(message, ex);
        PollStatusEventImpl?.Invoke(this, new PollStatusEventArgs
        {
            Status = PollStatus.StoppedDueToNetworkIssues,
            Message = message,
            Exception = ex
        });
    }

    private void ServerDisconnected(Exception? ex)
    {
        var message = "Disconnected from server";
        SetErrorStatus(message, ex);
    }

    private event EventHandler<ProfileChangedEventArgs>? RemoteProfileChangedImpl;
    public event EventHandler<ProfileChangedEventArgs>? RemoteProfileChanged
    {
        add
        {
            bool wasEmpty = RemoteProfileChangedImpl == null;
            RemoteProfileChangedImpl += value;
            if (wasEmpty && RemoteProfileChangedImpl != null)
            {
                _serverAdapter.ProfileDtoChanged += OnProfileDtoChanged;
            }
        }
        remove
        {
            RemoteProfileChangedImpl -= value;
            if (RemoteProfileChangedImpl == null)
            {
                _serverAdapter.ProfileDtoChanged -= OnProfileDtoChanged;
            }
        }
    }

    private event EventHandler<PollStatusEventArgs>? PollStatusEventImpl;
    public event EventHandler<PollStatusEventArgs>? PollStatusEvent
    {
        add => PollStatusEventImpl += value;
        remove => PollStatusEventImpl -= value;
    }

    private void OnEncryptionChanged()
    {
        if (_serverHelper.Encryption is { } encryption)
            _ = encryption.RefreshAsync();
    }

    private void OnSyncChanged()
    {
        if (RemoteProfileChangedImpl != null)
            _ = _singletonQueryTask.Run(QueryOnce);
    }

    private IOfficialSyncServer History => _serverAdapter as IOfficialSyncServer ?? throw new NotSupportedException();

    private ServerEncryption Encryption => _serverHelper.Encryption
        ?? throw new InvalidOperationException("Encryption policy is unavailable.");

    private static Profile ReadCurrent(WorkspaceCipher? cipher, ProfileDto dto)
    {
        if (cipher is null)
            return Profile.Create(dto);
        if (dto is { Type: ProfileType.Text, Text.Length: 0, HasData: false })
            return new TextProfile(string.Empty);
        return Profile.Create(cipher.Open(dto));
    }

    private async void OnProfileDtoChanged(ProfileDto dto)
    {
        try
        {
            var cipher = await Encryption.GetCipherAsync(CancellationToken.None);
            RemoteProfileChangedImpl?.Invoke(this, new ProfileChangedEventArgs { NewProfile = ReadCurrent(cipher, dto) });
        }
        catch (Exception ex)
        {
            _logger.Write($"Ignored clipboard notification ({ex.GetType().Name}).");
        }
    }

    private async void OnHistoryChanged(HistoryRecordDto dto)
    {
        try
        {
            var cipher = await Encryption.GetCipherAsync(CancellationToken.None);
            HistoryChanged?.Invoke(cipher?.Open(dto) ?? dto);
        }
        catch (Exception ex)
        {
            _logger.Write($"Ignored history notification ({ex.GetType().Name}).");
        }
    }

    public Task DownloadProfileDataAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return _historyTransferQueue.Download(profile, progress, cancellationToken);
    }

    public async Task<Profile> GetProfileAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var cipher = await Encryption.GetCipherAsync(cancellationToken);
            var profileDto = await _serverAdapter.GetCurrentProfileAsync(cancellationToken);
            if (profileDto is not null)
            {
                return ReadCurrent(cipher, profileDto);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _serverHelper.ThrowServerException("Failed to get remote profile", ex);
        }
        _serverHelper.ThrowServerException("Failed to get remote profile");
        return null;
    }

    public void OnSyncConfigChanged(SyncConfig syncConfig)
    {
        try
        {
            _serverAdapter.ApplyConfig();
            _serverHelper.InitializeAsync();
        }
        catch (Exception ex)
        {
            SetErrorStatus("Failed to apply config", ex);
        }
        _testAliveHelper.Restart();
    }

    public async Task SetProfileAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var cipher = await Encryption.GetCipherAsync(cancellationToken);
        await _historyTransferQueue.Upload(profile, progress, cancellationToken);
        // The queue authenticated the winning history record. Publish its identity, never a competing random stream.
        var dto = cipher is null
            ? await profile.ToProfileDto(cancellationToken)
            : new ProfileDto { Type = profile.Type, Hash = cipher.RemoteHash(await profile.GetHash(cancellationToken)) };
        await _serverAdapter.SetCurrentProfile(dto, cancellationToken);
    }

    public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        return _serverHelper.TestConnectionAsync(cancellationToken);
    }

    private void OnTestAliveSuccessed()
    {
        if (_disconnected)
        {
            _serverAdapter.StartListening();
        }
    }

    private void OnServerHelperExceptionOccurred()
    {
        _disconnected = true;
    }

    public void Dispose()
    {
        if (_serverHelper.Encryption is { } encryption)
            encryption.SyncChanged -= OnSyncChanged;
        if (_serverAdapter is OfficialAdapter official)
            official.EncryptionChanged -= OnEncryptionChanged;
        _serverAdapter.ServerDisconnected -= ServerDisconnected;
        _serverAdapter.ServerConnected -= ServerConnected;
        _singletonQueryTask.Cancel();
        _serverAdapter.ProfileDtoChanged -= OnProfileDtoChanged;
        if (_serverAdapter is IOfficialSyncServer historySyncServer)
        {
            historySyncServer.HistoryChanged -= OnHistoryChanged;
        }
        _serverHelper.ExceptionOccurred -= OnServerHelperExceptionOccurred;
        _serverAdapter.StopListening();
        _testAliveHelper.Dispose();
        if (_serverAdapter is IDisposable disposableAdapter)
        {
            disposableAdapter.Dispose();
        }
    }

    public Task<bool> SupportsHistoryTagsAsync(CancellationToken cancellationToken = default) =>
        History.SupportsHistoryTagsAsync(cancellationToken);

    public Task<bool> SupportsHistoryTitleAsync(CancellationToken cancellationToken = default) =>
        History.SupportsHistoryTitleAsync(cancellationToken);

    public async Task<HistoryRecordDto?> GetHistoryByProfileIdAsync(string profileId, CancellationToken cancellationToken = default)
    {
        var cipher = await Encryption.GetCipherAsync(cancellationToken);
        var id = cipher?.RemoteId(profileId) ?? profileId;
        var record = await History.GetHistoryByProfileIdAsync(id, cancellationToken);
        return record == null ? null : cipher?.Open(record, id) ?? record;
    }

    public async Task<IEnumerable<HistoryRecordDto>> GetHistoryAsync(
        int page = 1, DateTimeOffset? before = null, DateTimeOffset? after = null, DateTimeOffset? modifiedAfter = null,
        ProfileTypeFilter types = ProfileTypeFilter.All, string? searchText = null, bool? starred = null,
        bool sortByLastAccessed = false, CancellationToken token = default)
    {
        var cipher = await Encryption.GetCipherAsync(token);
        if (cipher is null)
            return await History.GetHistoryAsync(page, before, after, modifiedAfter, types, searchText, starred, sortByLastAccessed, token);

        async Task<List<HistoryRecordDto>> ReadPageAsync(int index)
        {
            var records = await History.GetHistoryAsync(index, before, after, modifiedAfter, types, null, starred, sortByLastAccessed, token);
            List<HistoryRecordDto> opened = [];
            foreach (var wire in records)
            {
                token.ThrowIfCancellationRequested();
                opened.Add(cipher.Open(wire));
            }
            return opened;
        }

        return string.IsNullOrEmpty(searchText)
            ? await ReadPageAsync(page)
            : await EncryptedHistory.SearchAsync(searchText, page, ReadPageAsync);
    }

    public async Task<string?> DownloadHistoryDataAsync(
        string profileId, string localPath, IProgress<HttpDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var cipher = await Encryption.GetCipherAsync(cancellationToken);
        if (cipher is null)
            return await History.DownloadHistoryDataAsync(profileId, localPath, progress, cancellationToken);

        var id = cipher.RemoteId(profileId);
        var record = await History.GetHistoryByProfileIdAsync(id, cancellationToken)
            ?? throw new RemoteHistoryNotFoundException("Missing encrypted history.");
        cipher.Open(record, id);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
        var temporary = Path.Combine(Path.GetDirectoryName(localPath)!, Path.GetRandomFileName());
        try
        {
            var transferDataHash = await History.DownloadHistoryDataAsync(id, temporary, progress, cancellationToken);
            var wire = EncryptedHistory.ToProfile(record, transferDataHash);
            var digest = await cipher.DecryptFileAsync(wire, temporary, localPath, cancellationToken);
            return record.Type == ProfileType.Group ? null : digest;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public async Task<HistoryRecordUpdateDto?> UpdateHistoryAsync(
        ProfileType type, string hash, HistoryRecordUpdateDto dto, CancellationToken cancellationToken = default)
    {
        var cipher = await Encryption.GetCipherAsync(cancellationToken);
        if (cipher is null)
            return await History.UpdateHistoryAsync(type, hash, dto, cancellationToken);

        var id = cipher.RemoteHash(hash);
        try
        {
            var result = await History.UpdateHistoryAsync(type, id, cipher.Attributes(type, id, dto, true), cancellationToken);
            return result == null ? null : cipher.Attributes(type, id, result, false);
        }
        catch (RemoteHistoryConflictException ex) when (ex.ServerRecord != null)
        {
            throw new RemoteHistoryConflictException(ex.Message, cipher.Attributes(type, id, ex.ServerRecord, false));
        }
    }

    public async Task<HistoryRecordDto> UploadHistoryAsync(
        HistoryRecordDto dto, FileHashInfo? file, IProgress<HttpDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var cipher = await Encryption.GetCipherAsync(cancellationToken);
        if (cipher is null)
            return await History.UploadHistoryAsync(dto, file, progress, cancellationToken);

        var profile = EncryptedHistory.ToProfile(dto) with { HasData = file != null, DataName = null };
        using var upload = await cipher.SealAsync(profile, file, cancellationToken);
        var wire = cipher.Seal(dto, upload.Profile);
        try
        {
            var response = await History.UploadHistoryAsync(wire, upload.File, progress, cancellationToken);
            return cipher.Open(response, Profile.GetProfileId(wire.Type, wire.Hash));
        }
        catch (RemoteHistoryConflictException ex) when (ex.ServerRecord != null)
        {
            throw new RemoteHistoryConflictException(ex.Message, cipher.Attributes(wire.Type, wire.Hash, ex.ServerRecord, false));
        }
    }

    public Task<DateTimeOffset> GetServerTimeAsync(CancellationToken cancellationToken = default) =>
        History.GetServerTimeAsync(cancellationToken);

    public Task<string> GetVersionAsync(CancellationToken cancellationToken = default) =>
        History.GetVersionAsync(cancellationToken);
}
