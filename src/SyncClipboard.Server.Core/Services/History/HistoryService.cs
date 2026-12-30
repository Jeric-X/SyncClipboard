using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Server.Core.Utilities.History;
using SyncClipboard.Shared.Utilities;
using Microsoft.AspNetCore.SignalR;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Exceptions;
using System.Collections.Concurrent;
using System.Linq.Expressions;

namespace SyncClipboard.Server.Core.Services.History;

public class HistoryService(ServerDbContext dbContext,
    IProfileEnv profileEnv,
    IHubContext<SyncClipboardHub, ISyncClipboardClient> hubContext,
    ILogger<HistoryService>? logger = null,
    PendingUploadStore? uploads = null,
    CurrentClipboardStore? clipboard = null,
    StorageQuotaService? quotas = null)
{
    public const string HARD_CODED_USER_ID = "default_user";

    internal EncryptionMode Mode { get; set; } = new();

    private readonly ILogger<HistoryService>? _logger = logger;
    private readonly PendingUploadStore _uploads = uploads ?? new PendingUploadStore(profileEnv);
    private readonly CurrentClipboardStore? _clipboard = clipboard;
    private readonly ServerDbContext _dbContext = dbContext;
    private readonly IProfileEnv _profileEnv = profileEnv;
    private readonly StorageQuotaService? _quotas = quotas;
    private readonly HistoryStorageUsage _usage = new(dbContext, logger, quotas);
    internal HistoryStorageUsage? UploadUsage => _quotas is null ? null : _usage;
    private readonly IHubContext<SyncClipboardHub, ISyncClipboardClient> _hubContext = hubContext;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _userChanges = new(StringComparer.Ordinal);

    internal static void ForgetDirectory(string directory) => _userChanges.TryRemove(directory, out _);

    // Match the lock order of PUT SyncClipboard.json so a concurrent upload cannot
    // republish a deleted attachment between the history write and the JSON replacement.
    private async Task<ScopeGuard> LockHistoryChangeAsync(string userId, bool mayDelete, CancellationToken token)
    {
        var changes = _userChanges.GetOrAdd(_profileEnv.GetUserDir(userId), static _ => new SemaphoreSlim(1, 1));
        var update = mayDelete && _clipboard is not null ? await _clipboard.LockUpdateAsync(userId, token) : null;
        try
        {
            await changes.WaitAsync(token);
        }
        catch
        {
            update?.Dispose();
            throw;
        }

        return new ScopeGuard(() =>
        {
            changes.Release();
            update?.Dispose();
        });
    }

    public async Task<(bool? Updated, HistoryRecordDto? Server)> Update(
        string userId,
        ProfileType type,
        string hash,
        HistoryRecordUpdateDto dto,
        CancellationToken token = default)
    {
        (dto.Tags, dto.Title) = HistoryRecordDto.NormalizeMetadata(dto.Tags, dto.Title, Mode.Enabled);

        using var guard = await LockHistoryChangeAsync(userId, dto.IsDelete is true, token);
        var existing = await Query(userId, type, hash, token);
        if (existing is null)
            return (null, null);

        var updated = await ApplyMetadataUpdateAsync(existing, dto, token);
        if (updated is null)
            return (null, null);

        await CommitUpdateAsync(existing, updated.Value, dto.Tags, dto.Title, token);

        return (updated, HistoryRecordDto.FromEntity(existing));
    }

    private async Task<bool?> ApplyMetadataUpdateAsync(
        HistoryRecordEntity existing, HistoryRecordUpdateDto dto, CancellationToken token)
    {
        dto.Version ??= existing.Version + 1;
        dto.LastModified ??= DateTimeOffset.UtcNow;
        if (!HistoryHelper.ShouldUpdate(existing.Version, dto.Version.Value,
            new DateTimeOffset(existing.LastModified), dto.LastModified.Value))
            return false;

        if (existing.IsDeleted && dto.IsDelete is false)
        {
            if (!AttachmentPathsAreLocal(existing) || !await CanRestoreAsync(existing, token))
                return null;

            await _usage.CheckNewRecordAsync(existing.UserId, token);
        }

        existing.LastModified = ResolveModificationTime(existing, dto.IsDelete, dto.LastModified.Value.UtcDateTime);
        ApplyOptionalUpdateFields(existing, dto);
        existing.Version = dto.Version.Value;
        return true;
    }

    private async Task<bool> CanRestoreAsync(HistoryRecordEntity existing, CancellationToken token)
    {
        var directory = _profileEnv.GetUserHistoryDir(existing.UserId);
        if (!Mode.Enabled)
            return await existing.ToProfile(directory).IsDataComplete(false, token);
        if (existing.TransferDataFile.Length == 0)
            return existing.Type == ProfileType.Text;

        var path = Profile.GetFullPath(directory, existing.Type, existing.Hash, existing.TransferDataFile);
        return await Utility.FileMatchesSHA256(path, existing.TransferDataHash, token);
    }

    private static DateTime ResolveModificationTime(HistoryRecordEntity existing, bool? incomingDeleted, DateTime incomingTime)
    {
        var latest = existing.LastModified > incomingTime ? existing.LastModified : incomingTime;
        if (!existing.IsDeleted || incomingDeleted != false)
            return latest;

        var now = DateTime.UtcNow;
        return now > latest ? now : latest;
    }

    private static void ApplyOptionalUpdateFields(HistoryRecordEntity existing, HistoryRecordUpdateDto dto)
    {
        if (dto.Tags is not null)
            existing.Tags = dto.Tags;
        existing.Title = dto.Title ?? existing.Title;
        if (dto.Starred.HasValue)
            existing.Stared = dto.Starred.Value;
        if (dto.Pinned.HasValue)
            existing.Pinned = dto.Pinned.Value;
        if (dto.IsDelete.HasValue)
            existing.IsDeleted = dto.IsDelete.Value;

        if (dto.LastAccessed.HasValue)
            existing.LastAccessed = dto.LastAccessed.Value.UtcDateTime;
    }

    private async Task NotifyProfileChangeAsync(HistoryRecordEntity entity, EncryptionMode? batchMode = null)
    {
        var mode = batchMode ?? Mode;
        if (_hubContext is null || mode.Pending)
            return;

        try
        {
            var historyRecordDto = HistoryRecordDto.FromEntity(entity);
            var client = _hubContext.Clients.User(entity.UserId);
            if (mode.Enabled)
                await client.EncryptedHistoryChanged(historyRecordDto);
            else
                await client.RemoteHistoryChanged(historyRecordDto);
        }
        catch { }
    }

    public async Task<List<HistoryRecordDto>> GetListAsync(
        string userId,
        int page,
        int pageSize,
        DateTime? before = null,
        DateTime? after = null,
        ProfileTypeFilter types = ProfileTypeFilter.All,
        string? searchText = null,
        bool? starred = null,
        DateTime? modifiedAfter = null,
        bool sortByLastAccessed = false,
        bool onlyUntagged = false,
        IReadOnlyCollection<string>? tags = null,
        bool searchTitles = false,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        token.ThrowIfCancellationRequested();
        var query = ApplyTagFilter(RecordsFor(userId).AsNoTracking(), tags, onlyUntagged);

        if (after.HasValue)
        {
            var afterUtc = after.Value.ToUniversalTime();
            query = sortByLastAccessed
                ? query.Where(r => r.LastAccessed >= afterUtc)
                : query.Where(r => r.CreateTime >= afterUtc);
        }

        if (before.HasValue)
        {
            var beforeUtc = before.Value.ToUniversalTime();
            query = sortByLastAccessed
                ? query.Where(r => r.LastAccessed < beforeUtc)
                : query.Where(r => r.CreateTime < beforeUtc);
        }

        if (types != ProfileTypeFilter.All)
        {
            var includedTypes = Enum.GetValues<ProfileType>()
                .Where(t => (types & (ProfileTypeFilter)(1 << (int)t)) != 0)
                .ToList();

            if (includedTypes.Count == 0)
            {
                return [];
            }

            query = query.Where(r => includedTypes.Contains(r.Type));
        }

        query = HistorySearch.Apply(query, searchText, searchTitles);

        if (starred.HasValue)
        {
            var flag = starred.Value;
            query = query.Where(r => r.Stared == flag);
        }

        if (modifiedAfter.HasValue)
        {
            var modifiedAfterUtc = modifiedAfter.Value.ToUniversalTime();
            query = query.Where(r => r.LastModified >= modifiedAfterUtc);
        }

        query = sortByLastAccessed
            ? query.OrderByDescending(r => r.LastAccessed).ThenByDescending(r => r.ID)
            : query.OrderByDescending(r => r.CreateTime).ThenByDescending(r => r.ID);

        var skip = (long)(page - 1) * pageSize;

        var list = await query
            .Skip((int)skip)
            .Take(pageSize)
            .ToListAsync(token);

        return list.Select(HistoryRecordDto.FromEntity).ToList();
    }

    private static IQueryable<HistoryRecordEntity> ApplyTagFilter(
        IQueryable<HistoryRecordEntity> query, IReadOnlyCollection<string>? tags, bool onlyUntagged)
    {
        var names = HistoryTags.NormalizeNames(tags ?? []);
        if (names.Length > 0 && onlyUntagged)
            throw new ArgumentException("Tags and untagged filter cannot be combined.");
        if (names.Length > 0)
            query = query.Where(r => r.Tags != null && r.Tags.Any(name => names.Contains(name)));
        if (onlyUntagged)
            query = query.Where(r => r.Tags == null || r.Tags.Length == 0);

        return query;
    }

    public async Task AddProfile(string userId, Profile profile, CancellationToken token, FileHashInfo? transferData = null)
    {
        var historyDir = _profileEnv.GetUserHistoryDir(userId);
        var extractedBytes = await ValidateTransferDataAsync(userId, profile, transferData, token);
        using var extraction = transferData is not null && profile is GroupProfile group
            ? new ScopeGuard(group.DiscardPendingExtraction) : null;
        var type = profile.Type;
        var hash = await profile.GetHash(token);

        // Orphan cleanup must not see the new directory before the record is saved.
        using var guard = await LockHistoryChangeAsync(userId, mayDelete: false, token);
        var existing = await Query(userId, type, hash, token);
        var directory = Profile.QueryGetWorkingDir(historyDir, type, hash);
        var addsRecord = existing is null || existing.IsDeleted;
        HistoryRecordEntity entity;
        using (profile.HasTransferData ? _usage.Track(userId, directory, token, transferData?.Path) : null)
        {
            await _usage.CheckUploadAsync(userId, profile, directory, transferData?.Path, extractedBytes, addsRecord, token);
            if (transferData is not null)
                MoveAttachment(profile, historyDir);

            entity = await profile.ToHistoryEntity(historyDir, userId, token);
        }

        if (existing is null)
        {
            await _dbContext.HistoryRecords.AddAsync(entity, token);
        }
        else
        {
            RefreshExistingRecord(existing, entity);
        }

        await _dbContext.SaveChangesAsync(token);
        await NotifyProfileChangeAsync(existing ?? entity);
    }

    private async Task<long> SetTransferDataAsync(string userId, Profile profile, FileHashInfo file, CancellationToken token)
    {
        if (profile is not GroupProfile group || _quotas is null)
        {
            await profile.SetTransferData(file, true, token);
            return 0;
        }

        var (maxExtractedBytes, code) = await _usage.GetExtractionLimitAsync(userId, token);
        try
        {
            return await group.SetTransferData(file, maxExtractedBytes, token);
        }
        catch (GroupProfile.ExtractionLimitExceededException ex)
        {
            throw new HistoryQuotaException(code, ex);
        }
    }

    private async Task<long> ValidateTransferDataAsync(
        string userId, Profile profile, FileHashInfo? transferData, CancellationToken token)
    {
        if (transferData is null)
            return 0;

        try
        {
            return await SetTransferDataAsync(userId, profile, transferData, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not HistoryQuotaException)
        {
            throw new HistoryTransferDataException("Hash is not match data.", ex);
        }
    }

    private static void MoveAttachment(Profile profile, string historyDir)
    {
        try
        {
            profile.MoveTransferData(historyDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new HistoryTransferDataException("Cannot move the uploaded attachment.", ex);
        }
    }

    private static void RefreshExistingRecord(HistoryRecordEntity existing, HistoryRecordEntity entity)
    {
        existing.LastAccessed = DateTime.UtcNow;
        existing.IsDeleted = false;
        existing.LastModified = DateTime.UtcNow;
        existing.TransferDataFile = entity.TransferDataFile;
        existing.TransferDataHash = entity.TransferDataHash;
        existing.FilePaths = entity.FilePaths;
        existing.Version++;
    }

    public async Task<string?> GetRecentTransferFile(string userId, string fileName, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        var directory = _profileEnv.GetUserHistoryDir(userId);
        var records = RecordsFor(userId).AsNoTracking()
            .Where(r => !r.IsDeleted && r.TransferDataFile != string.Empty)
            .OrderByDescending(r => r.LastAccessed);
        await foreach (var record in records.AsAsyncEnumerable().WithCancellation(token))
        {
            if (Path.GetFileName(record.TransferDataFile) != fileName || !AttachmentPathsAreLocal(record))
                continue;

            var path = Profile.GetFullPath(directory, record.Type, record.Hash, record.TransferDataFile);
            if (File.Exists(path) && (!Mode.Enabled || await Utility.FileMatchesSHA256(path, record.TransferDataHash, token)))
                return path;
        }
        return null;
    }

    public async Task<FileHashInfo?> GetTransferDataByProfileId(
        string userId, string profileId, CancellationToken token = default)
    {
        if (!Profile.ParseProfileId(profileId, out var type, out var hash) || string.IsNullOrEmpty(hash))
        {
            return null;
        }

        using var guard = await LockHistoryChangeAsync(userId, mayDelete: false, token);

        var entity = await Query(userId, type, hash, token);
        if (entity is null || entity.IsDeleted || !AttachmentPathsAreLocal(entity))
        {
            return null;
        }

        try
        {
            return await PrepareTransferData(entity, token);
        }
        catch (LocalProfileDataUnavailableException ex)
        {
            throw new HistoryTransferDataException("Stored transfer data is invalid and cannot be regenerated.", ex);
        }
    }

    private async Task<FileHashInfo?> PrepareTransferData(HistoryRecordEntity entity, CancellationToken token)
    {
        var historyDir = _profileEnv.GetUserHistoryDir(entity.UserId);
        if (Mode.Enabled)
        {
            if (entity.TransferDataFile.Length == 0)
                return null;
            var path = Profile.GetFullPath(historyDir, entity.Type, entity.Hash, entity.TransferDataFile);
            if (!await Utility.FileMatchesSHA256(path, entity.TransferDataHash, token))
                throw new HistoryTransferDataException("Invalid encrypted attachment.");
            return new FileHashInfo(path, entity.TransferDataHash!);
        }

        var profile = entity.ToProfile(historyDir);
        var transferData = profile is GroupProfile group
            ? await group.PrepareTransferData(historyDir, dir => _usage.Track(entity.UserId, dir, token), token)
            : await profile.PrepareTransferData(historyDir, token);
        if (transferData is null)
        {
            return null;
        }

        var persistentInfo = await profile.Persist(historyDir, token);
        UpdateEntityLocalData(entity, persistentInfo, persistentInfo.TransferDataHash);
        await _dbContext.SaveChangesAsync(token);
        return transferData;
    }

    private IQueryable<HistoryRecordEntity> RecordsFor(string userId) =>
        _dbContext.HistoryRecords.Where(r => r.UserId == userId);

    private Task<HistoryRecordEntity?> Query(
        string userId, ProfileType type, string hash, CancellationToken token, bool track = true, bool activeOnly = false)
    {
        var records = RecordsFor(userId);
        if (activeOnly)
            records = records.Where(r => !r.IsDeleted);
        if (!track)
            records = records.AsNoTracking();

        return records.FirstOrDefaultAsync(r => r.Type == type && EF.Functions.Collate(r.Hash, "NOCASE") == hash, token);
    }

    private bool AttachmentPathsAreLocal(HistoryRecordEntity entity)
    {
        // Shared profiles support absolute paths. Server attachments must stay inside this record's directory.
        var historyDir = _profileEnv.GetUserHistoryDir(entity.UserId);
        var directory = Path.GetFullPath(Profile.QueryGetWorkingDir(historyDir, entity.Type, entity.Hash));
        var prefix = directory + Path.DirectorySeparatorChar;
        bool InDirectory(string path) => !string.IsNullOrEmpty(path)
            && Path.GetFullPath(Profile.GetFullPath(directory, path)).StartsWith(prefix, StringComparison.Ordinal);

        return (string.IsNullOrEmpty(entity.TransferDataFile) || InDirectory(entity.TransferDataFile))
            && entity.FilePaths.All(InDirectory);
    }

    public async Task<HistoryRecordDto?> GetByTypeAndHashAsync(string userId, ProfileType type, string hash, CancellationToken token = default)
    {
        var entity = await Query(userId, type, hash, token, track: false);
        if (entity is null)
        {
            return null;
        }

        return HistoryRecordDto.FromEntity(entity);
    }

    public async Task<Profile?> GetExistingProfileAsync(string userId, ProfileType type, string hash, CancellationToken token = default)
    {
        var entity = await TouchExistingAsync(userId, type, hash, token);
        return entity?.ToProfile(_profileEnv.GetUserHistoryDir(userId));
    }

    internal async Task<ProfileDto?> GetEncryptedProfileAsync(
        string userId, ProfileType type, string hash, CancellationToken token)
    {
        var entity = await TouchExistingAsync(userId, type, hash, token);
        if (entity is null)
            return null;

        return new ProfileDto
        {
            Type = entity.Type,
            Hash = entity.Hash,
            Text = entity.Text,
            Size = entity.Size,
            HasData = entity.TransferDataFile.Length != 0,
            DataName = entity.TransferDataFile.Length == 0 ? null : entity.TransferDataFile,
            TransferDataHash = entity.TransferDataHash
        };
    }

    private async Task<HistoryRecordEntity?> TouchExistingAsync(
        string userId, ProfileType type, string hash, CancellationToken token)
    {
        using var guard = await LockHistoryChangeAsync(userId, mayDelete: false, token);
        // AddProfile reacquires the lock after upload validation. Don't track a record we cannot reuse.
        var entity = await Query(userId, type, hash, token, activeOnly: true);
        if (entity is null)
            return null;

        if (!AttachmentPathsAreLocal(entity))
        {
            _dbContext.Entry(entity).State = EntityState.Detached;
            return null;
        }

        entity.LastModified = DateTime.UtcNow;
        entity.LastAccessed = DateTime.UtcNow;
        entity.Version++;
        await _dbContext.SaveChangesAsync(token);
        await NotifyProfileChangeAsync(entity);

        return entity;
    }

    public async Task<HistoryRecordDto> AddRecordDto(
        string userId, HistoryRecordDto incoming, string? declaredTransferDataHash,
        Stream? transferFileStream, CancellationToken token = default)
    {
        if (Mode.Enabled)
            EncryptedPayload.ValidateUpload(incoming, transferFileStream is not null, declaredTransferDataHash);
        else if (transferFileStream is not null && !Utility.IsValidSHA256(incoming.Hash))
            throw new ArgumentException("Invalid history hash.");

        var record = incoming.ToEntity(userId, Mode.Enabled);
        using var guard = await LockHistoryChangeAsync(userId, record.IsDeleted, token);
        var existing = await Query(userId, record.Type, record.Hash, token);
        if (existing is null)
        {
            await StoreRecordDataAsync(record, declaredTransferDataHash, transferFileStream, restoring: false, token);
            await _dbContext.HistoryRecords.AddAsync(record, token);
            await SaveHistoryAsync(record, token);
            return HistoryRecordDto.FromEntity(record);
        }

        var restoring = existing.IsDeleted && !record.IsDeleted;
        if (restoring)
            await RestoreRecordAsync(existing, record, declaredTransferDataHash, transferFileStream, token);
        else if (Mode.Enabled && transferFileStream is not null)
            await VerifyDuplicateAsync(transferFileStream, declaredTransferDataHash!, token);

        var updated = restoring || HistoryHelper.ShouldUpdate(existing.Version, record.Version,
            existing.LastModified, record.LastModified);
        if (updated)
            ApplyUploadMetadata(existing, record);

        await CommitUpdateAsync(existing, updated, record.Tags, record.Title, token);
        return HistoryRecordDto.FromEntity(existing);
    }

    private static async Task VerifyDuplicateAsync(Stream stream, string expectedHash, CancellationToken token)
    {
        // A duplicate may use a fresh nonce. Verify the stream but keep the original description and file together.
        if (!Utility.SHA256Same(await Utility.CalculateSHA256(stream, token), expectedHash))
            throw new HistoryTransferDataException("Invalid encrypted attachment.");
    }

    private async Task RestoreRecordAsync(HistoryRecordEntity existing, HistoryRecordEntity incoming,
        string? transferHash, Stream? stream, CancellationToken token)
    {
        if (!AttachmentPathsAreLocal(existing))
            throw new HistoryTransferDataException("Invalid stored attachment path.");
        if (Mode.Enabled && (stream is not null) != (existing.TransferDataFile.Length != 0))
            throw new ArgumentException("Cannot change attachment presence on restore.");

        await StoreRecordDataAsync(existing, transferHash, stream, restoring: true, token);
        if (Mode.Enabled)
        {
            existing.Text = incoming.Text;
            existing.Size = incoming.Size;
        }
    }

    private async Task CommitUpdateAsync(
        HistoryRecordEntity existing, bool updated, string[]? tags, string? title, CancellationToken token)
    {
        if (updated || BackfillMissingMetadata(existing, tags, title))
            await SaveHistoryAsync(existing, token, metadataOnly: !updated);
    }

    private static bool BackfillMissingMetadata(HistoryRecordEntity existing, string[]? tags, string? title)
    {
        var backfillTags = existing.Tags is null && tags is { Length: > 0 };
        var backfillTitle = existing.Title is null && title is { Length: > 0 };
        if (backfillTags)
            existing.Tags = tags;
        if (backfillTitle)
            existing.Title = title;
        return backfillTags || backfillTitle;
    }

    private async Task StoreRecordDataAsync(
        HistoryRecordEntity entity, string? transferHash, Stream? stream, bool restoring, CancellationToken token)
    {
        var addsRecord = restoring || !entity.IsDeleted;
        if (stream is not null)
        {
            await SaveTransferDataAsync(entity, transferHash, stream, addsRecord, token);
            return;
        }

        if (!Mode.Enabled)
        {
            var profile = entity.ToProfile(_profileEnv.GetUserHistoryDir(entity.UserId));
            if (!await profile.IsLocalDataValid(quick: restoring, token))
                throw new ArgumentException("Local data is missing or does not match the profile hash.");
        }
        if (addsRecord)
            await _usage.CheckNewRecordAsync(entity.UserId, token);
    }

    private static void ApplyUploadMetadata(HistoryRecordEntity existing, HistoryRecordEntity incoming)
    {
        existing.LastModified = ResolveModificationTime(existing, incoming.IsDeleted, incoming.LastModified);
        existing.Version = Math.Max(incoming.Version, existing.Version + 1);
        existing.CreateTime = incoming.CreateTime;
        existing.LastAccessed = incoming.LastAccessed;
        existing.Stared = incoming.Stared;
        existing.Pinned = incoming.Pinned;
        existing.IsDeleted = incoming.IsDeleted;
        existing.Title = incoming.Title ?? existing.Title;
        existing.Tags = incoming.Tags ?? existing.Tags;
    }

    private static void UpdateEntityLocalData(
        HistoryRecordEntity entity, ProfilePersistentInfo persistentInfo, string? transferDataHash)
    {
        entity.TransferDataFile = persistentInfo.TransferDataFile ?? string.Empty;
        entity.TransferDataHash = transferDataHash;
        entity.FilePaths = persistentInfo.FilePaths;
        entity.Text = persistentInfo.Text;
        entity.Size = persistentInfo.Size;
    }

    private async Task SaveTransferDataAsync(
        HistoryRecordEntity entity, string? declaredTransferDataHash,
        Stream transferFileStream, bool addsRecord, CancellationToken token)
    {
        var historyDir = _profileEnv.GetUserHistoryDir(entity.UserId);
        var profile = Mode.Enabled ? null : entity.ToProfile(historyDir);
        try
        {
            var name = profile is null ? entity.Hash + ".sc" : Path.GetFileName(profile.GetTransferDataSavePath(historyDir))
                ?? throw new HistoryTransferDataException("Profile does not support transfer data.");

            // Stage and verify both formats before touching an existing attachment. Only plaintext can be extracted.
            using var upload = _uploads.BeginUpload(entity.UserId);
            var path = upload.CreateDataPath(name);
            await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await HistoryStorageUsage.CopyAsync(UploadUsage, entity.UserId, path, transferFileStream, fs, token);

            var hash = await Utility.VerifyFileSHA256(path, declaredTransferDataHash, token);
            var extractedBytes = profile is null ? 0
                : await SetTransferDataAsync(entity.UserId, profile, new FileHashInfo(path, hash), token);
            var directory = Profile.QueryGetWorkingDir(historyDir, entity.Type, entity.Hash);
            using var change = _usage.Track(entity.UserId, directory, token, path);
            await _usage.CheckUploadAsync(entity.UserId, profile, directory, path, extractedBytes, addsRecord, token);

            if (profile is null)
            {
                Directory.CreateDirectory(directory);
                File.Move(path, Path.Combine(directory, name), overwrite: true);
                entity.TransferDataFile = name;
                entity.TransferDataHash = hash;
                return;
            }

            var verifiedHash = profile.TransferDataHash
                ?? throw new HistoryTransferDataException("Verified transfer data has no SHA-256 hash.");
            profile.MoveTransferData(historyDir);
            var persistentInfo = await profile.Persist(historyDir, token);
            UpdateEntityLocalData(entity, persistentInfo, verifiedHash);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or LocalProfileDataUnavailableException)
        {
            throw new HistoryTransferDataException("History transfer data failed validation.", ex);
        }
    }

    private async Task SaveHistoryAsync(HistoryRecordEntity record, CancellationToken token, bool metadataOnly = false)
    {
        if (record.IsDeleted)
            await SaveDeletionsAsync(record.UserId, [record], token);
        else
            await _dbContext.SaveChangesAsync(token);

        await NotifyProfileChangeAsync(record);
        if (!metadataOnly)
            await DeleteProfileDataIfNeed(record, token);
    }

    private Task DeleteProfileDataIfNeed(HistoryRecordEntity entity, CancellationToken token)
    {
        return DeleteProfileData(entity, false, token);
    }

    private async Task DeleteProfileData(HistoryRecordEntity entity, bool force, CancellationToken token)
    {
        if (!force && entity.IsDeleted == false)
        {
            return;
        }

        var workingDir = Profile.QueryGetWorkingDir(_profileEnv.GetUserHistoryDir(entity.UserId), entity.Type, entity.Hash);
        if (!Directory.Exists(workingDir))
            return;

        using var change = _usage.Track(entity.UserId, workingDir, token);
        await Task.Run(() =>
        {
            try
            {
                Directory.Delete(workingDir, true);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger?.LogWarning(ex, "Cannot delete history directory for record {RecordId} of {UserId}.",
                    entity.ID, entity.UserId);
            }
        }, token);
    }

    internal async Task RemoveOutOfDateDeletedRecords(string userId, CancellationToken token)
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var expired = RecordsFor(userId).Where(r => r.IsDeleted && r.LastModified < cutoff);
        if (!await expired.AnyAsync(token))
            return;

        // Recheck eligibility after any in-flight restore has finished.
        using var guard = await LockHistoryChangeAsync(userId, mayDelete: false, token);
        await expired.ExecuteDeleteAsync(token);
    }

    internal async Task ApplyRetentionPolicyAsync(string userId, CancellationToken token)
    {
        var policy = await _dbContext.UserHistorySettings.AsNoTracking().SingleOrDefaultAsync(s => s.UserId == userId, token);
        if (policy is null)
            return;

        var cleanup = new HistoryManagerHelper<HistoryRecordEntity, DateTime>(new CleanupRepository(this, policy));
        // A legacy retention period can extend beyond the earliest representable timestamp.
        if (policy.HistoryRetentionMinutes <= DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute)
            await cleanup.RemoveExpiredInBatchesAsync(token);
        await cleanup.SetRecordsMaxCount(policy.MaxSavedHistoryCount, token);
    }

    internal async Task ResetForModeChangeAsync(string userId)
    {
        using var guard = await LockHistoryChangeAsync(userId, true, CancellationToken.None);
        var empty = await new TextProfile(string.Empty).ToProfileDto(CancellationToken.None);
        await _clipboard!.SaveAsync(userId, empty, CancellationToken.None);
        await RecordsFor(userId).ExecuteDeleteAsync();
        var directory = _profileEnv.GetUserDir(userId);
        foreach (var path in Directory.EnumerateFiles(directory, "SyncClipboard.json.*.tmp"))
            File.Delete(path);
        string[] folders = [_profileEnv.GetUserHistoryDir(userId), Path.Combine(directory, "uploads")];
        foreach (var path in folders)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (DirectoryNotFoundException) when (!File.Exists(path) && !Directory.Exists(path)) { }
        }
        _uploads.Forget(userId);
        await _dbContext.UserStorageQuotas.Where(q => q.UserId == userId)
            .ExecuteUpdateAsync(update => update.SetProperty(q => q.UsedBytes, 0L));
    }

    public async Task<int> ClearAllAsync(string userId, CancellationToken token = default)
    {
        using var guard = await LockHistoryChangeAsync(userId, true, token);
        var records = await RecordsFor(userId).ToListAsync(token);
        _dbContext.HistoryRecords.RemoveRange(records);
        await SaveDeletionsAsync(userId, records, token, clearAll: true);

        foreach (var rec in records)
            await DeleteProfileData(rec, true, token);

        return records.Count;
    }

    private async Task<HistoryRecordEntity?> FindCurrentAttachmentAsync(
        CurrentClipboardStore clipboard, string userId, IReadOnlyCollection<HistoryRecordEntity> records, CancellationToken token)
    {
        ProfileDto? current;
        try
        {
            current = await clipboard.ReadAsync(userId, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            _logger?.LogWarning(ex, "Cannot read the current clipboard. Continuing history cleanup for {UserId}.", userId);
            return null;
        }

        if (current is not { HasData: true })
            return null;

        return records.FirstOrDefault(r => r.Type == current.Type
            && string.Equals(r.Hash, current.Hash, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<int> SaveDeletionsAsync(string userId, IReadOnlyCollection<HistoryRecordEntity> records,
        CancellationToken token, bool clearAll = false, HashSet<int>? skipped = null)
    {
        if (_clipboard is null)
            return await _dbContext.SaveChangesAsync(token);

        HistoryRecordEntity? attachment = null;
        if (!clearAll)
        {
            attachment = await FindCurrentAttachmentAsync(_clipboard, userId, records, token);
            if (attachment is null)
                return await _dbContext.SaveChangesAsync(token);
        }

        var empty = await new TextProfile(string.Empty).ToProfileDto(token);
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(token);
        // Keep the other changes pending so retention can retry the batch without the failed record.
        var saved = await _dbContext.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
        try
        {
            await _clipboard.SaveAsync(userId, empty, token);
        }
        catch (Exception ex) when (skipped is not null && attachment is not null
            && ex is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            await transaction.RollbackAsync(token);
            skipped.Add(attachment.ID);
            _dbContext.Entry(attachment).State = EntityState.Detached;
            _logger?.LogWarning(ex, "Skipping history record {RecordId} for {UserId} during cleanup.", attachment.ID, userId);
            return await _dbContext.SaveChangesAsync(token);
        }
        await transaction.CommitAsync(CancellationToken.None);
        _dbContext.ChangeTracker.AcceptAllChanges();
        return saved;
    }

    private sealed class CleanupRepository(HistoryService service, UserHistorySettingsEntity policy)
        : IHistoryEntityRepository<HistoryRecordEntity, DateTime>
    {
        private readonly List<HistoryRecordEntity> _batch = [];
        private readonly HashSet<int> _skipped = [];
        private ScopeGuard? _guard;
        private EncryptionMode? _batchMode;

        public DbSet<HistoryRecordEntity> RecordDbSet => service._dbContext.HistoryRecords;
        public uint HistoryRetentionMinutes => policy.HistoryRetentionMinutes;
        public Expression<Func<HistoryRecordEntity, bool>> QueryCount =>
            entity => entity.UserId == policy.UserId && !entity.IsDeleted;
        public Expression<Func<HistoryRecordEntity, bool>> AutoDeletePredicate =>
            entity => entity.UserId == policy.UserId && !entity.Stared && !entity.Pinned && !entity.IsDeleted
                      && !_skipped.Contains(entity.ID)
                      && (!policy.ProtectTaggedRecords || entity.Tags == null || entity.Tags.Length == 0)
                      && (!policy.ProtectTitledRecords || string.IsNullOrEmpty(entity.Title));
        public Expression<Func<HistoryRecordEntity, DateTime>> QueryLastActivityTime => entity =>
            entity.LastModified > entity.LastAccessed ? entity.LastModified : entity.LastAccessed;
        public Expression<Func<HistoryRecordEntity, DateTime>> QueryDeleteOrderBy => QueryLastActivityTime;

        public Task MarkForDeletionAsync(HistoryRecordEntity entity, CancellationToken token)
        {
            _batch.Add(entity);
            entity.IsDeleted = true;
            entity.LastModified = DateTime.UtcNow;
            entity.Version++;
            return Task.CompletedTask;
        }

        public async Task<int> SaveChangesAsync(CancellationToken token)
        {
            // The background cleaner has no request mode and can span multiple users and modes.
            _batchMode = await EncryptionModeService.ReadStoredAsync(service._profileEnv, policy.UserId, token);
            return await service.SaveDeletionsAsync(policy.UserId, _batch, token, skipped: _skipped);
        }

        public async Task OnRecordDeletedAsync(HistoryRecordEntity entity, CancellationToken token)
        {
            if (_skipped.Contains(entity.ID))
                return;

            token.ThrowIfCancellationRequested();
            await service.NotifyProfileChangeAsync(entity, _batchMode);
            try
            {
                await service.DeleteProfileDataIfNeed(entity, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                service._logger?.LogWarning(ex, "Failed to clean up deleted history record {RecordId} for {UserId}.",
                    entity.ID, entity.UserId);
            }
        }

        public async Task OnBatchStartAsync(CancellationToken token)
        {
            _guard = await service.LockHistoryChangeAsync(policy.UserId, true, token);
        }

        public async Task OnBatchEndAsync(CancellationToken token)
        {
            service._dbContext.ChangeTracker.Clear();
            _guard?.Dispose();
            _guard = null;
            if (_batch.Count > 0)
            {
                _batch.Clear();
                await Task.Delay(TimeSpan.FromSeconds(10), token);
            }
        }
    }

    internal long GetHistoryFileBytes(string userId, CancellationToken token) =>
        HistoryDirectoryScanner.Measure(_profileEnv.GetUserHistoryDir(userId), _logger, token, bestEffort: true) ?? 0;

    internal Task<long> CountActiveAsync(string? userId, CancellationToken token)
    {
        var records = userId is null
            ? _dbContext.HistoryRecords.Where(r => _dbContext.Users.Any(u => u.UserId == r.UserId))
            : RecordsFor(userId);
        return records.LongCountAsync(r => !r.IsDeleted, token);
    }

    public async Task<HistoryStatisticsDto> GetStatisticsAsync(string userId, CancellationToken token = default)
    {
        // Display only. Concurrent changes may occur between the database query and the directory scan.
        var statistics = await RecordsFor(userId).GroupBy(r => r.UserId)
            .Select(group => new HistoryStatisticsDto
            {
                TotalCount = group.Count(),
                StarredCount = group.Count(r => r.Stared),
                DeletedCount = group.Count(r => r.IsDeleted)
            }).SingleOrDefaultAsync(token) ?? new HistoryStatisticsDto();
        var totalFileSizeBytes = GetHistoryFileBytes(userId, token);

        // 转换为MB，保留两位小数
        double totalFileSizeMB = totalFileSizeBytes / (1024.0 * 1024.0);
        totalFileSizeMB = Math.Round(totalFileSizeMB, 2);

        // 如果不是0但是显示为0，则显示为0.01
        if (totalFileSizeBytes > 0 && totalFileSizeMB == 0)
        {
            totalFileSizeMB = 0.01;
        }

        statistics.ActiveCount = statistics.TotalCount - statistics.DeletedCount;
        statistics.TotalFileSizeMB = totalFileSizeMB;
        return statistics;
    }

    internal async Task CleanOrphanedFolders(string userId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = _profileEnv.GetUserHistoryDir(userId);
        if (!Directory.Exists(root))
            return;

        using var guard = await LockHistoryChangeAsync(userId, mayDelete: false, token);
        var active = await RecordsFor(userId)
            .Where(r => !r.IsDeleted)
            .Select(r => Profile.GetWorkingDirName(r.Type, r.Hash))
            .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, token);
        var foundOrphans = false;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                token.ThrowIfCancellationRequested();
                if (IsOrphanedFolder(directory, active))
                {
                    foundOrphans = true;
                    DeleteOrphanedFolder(directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Cannot enumerate history directories under {Root}.", root);
        }

        // Orphans may predate the account and have never been charged. Count what remains once per user.
        if (foundOrphans)
            await RecalculateAfterCleanupAsync(userId, token);
    }

    private static bool IsOrphanedFolder(string directory, HashSet<string> active)
    {
        var name = Path.GetFileName(directory);
        var parts = name.Split('_', 2);
        return parts.Length == 2 && Enum.TryParse<ProfileType>(parts[0], out _) && !active.Contains(name);
    }

    private async Task RecalculateAfterCleanupAsync(string userId, CancellationToken token)
    {
        if (_quotas is null)
            return;

        try
        {
            await _quotas.RecalculateUsageAsync(userId, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
        {
            _logger?.LogWarning(ex, "Cannot recalculate history usage after orphan cleanup for {UserId}.", userId);
        }
    }

    private void DeleteOrphanedFolder(string directory)
    {
        try
        {
            Directory.Delete(directory, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Cannot delete orphaned history directory {Directory}.", directory);
        }
    }
}
