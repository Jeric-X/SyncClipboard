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
        using var guard = await LockHistoryChangeAsync(userId, dto.IsDelete is true, token);

        var existing = await Query(userId, type, hash, token);
        if (existing is null)
        {
            return (null, null);
        }

        if (dto.Tags is not null)
            dto.Tags = HistoryTags.Normalize(dto.Tags);
        dto.Title = HistoryTitles.Normalize(dto.Title);

        var updated = await ApplyMetadataUpdateAsync(existing, dto, token);
        if (updated is null)
            return (null, null);

        if (updated.Value || BackfillMissingMetadata(existing, dto.Tags, dto.Title))
        {
            await SaveHistoryAsync(existing, token);
            await NotifyProfileChangeAsync(existing);
            if (updated.Value)
                await DeleteProfileDataIfNeed(existing, token);
        }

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
            if (!AttachmentPathsAreLocal(existing)
                || !await existing.ToProfile(_profileEnv.GetUserHistoryDir(existing.UserId)).IsDataComplete(false, token))
                return null;

            await _usage.CheckNewRecordAsync(existing.UserId, token);
        }

        existing.LastModified = ResolveModificationTime(existing, dto.IsDelete, dto.LastModified.Value.UtcDateTime);
        ApplyOptionalUpdateFields(existing, dto);
        existing.Version = dto.Version.Value;
        return true;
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

    private async Task NotifyProfileChangeAsync(HistoryRecordEntity entity)
    {
        if (_hubContext is null)
            return;

        try
        {
            var historyRecordDto = HistoryRecordDto.FromEntity(entity);
            await _hubContext.Clients.User(entity.UserId).RemoteHistoryChanged(historyRecordDto);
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
            if (File.Exists(path))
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

        return entity.ToProfile(_profileEnv.GetUserHistoryDir(userId));
    }

    public async Task<HistoryRecordDto> AddRecordDto(
        string userId, HistoryRecordDto incoming, string? declaredTransferDataHash,
        Stream? transferFileStream, CancellationToken token = default)
    {
        if (transferFileStream is not null && !Utility.IsValidSHA256(incoming.Hash))
            throw new ArgumentException("Invalid history hash.");
        if (incoming.Tags is not null)
            incoming.Tags = HistoryTags.Normalize(incoming.Tags);
        incoming.Title = HistoryTitles.Normalize(incoming.Title);

        using var guard = await LockHistoryChangeAsync(userId, incoming.IsDeleted, token);

        var existing = await Query(userId, incoming.Type, incoming.Hash, token);
        if (existing is not null)
        {
            return await UpdateExistingRecordDto(
                userId, incoming, existing, declaredTransferDataHash, transferFileStream, token);
        }

        return await AddNewRecordDto(userId, incoming, declaredTransferDataHash, transferFileStream, token);
    }

    private async Task<HistoryRecordDto> UpdateExistingRecordDto(
        string userId, HistoryRecordDto incoming, HistoryRecordEntity existing,
        string? declaredTransferDataHash, Stream? transferFileStream, CancellationToken token)
    {
        var restoring = existing.IsDeleted && !incoming.IsDeleted;
        if (restoring)
            await EnsureExistingRecordData(existing, declaredTransferDataHash, transferFileStream, token);

        var shouldUpdate = restoring || HistoryHelper.ShouldUpdate(existing.Version, incoming.Version,
            new DateTimeOffset(existing.LastModified), incoming.LastModified);
        if (shouldUpdate)
        {
            var updatedEntity = incoming.ToEntity(userId);
            updatedEntity.Version = Math.Max(incoming.Version, existing.Version + 1);
            updatedEntity.LastModified = ResolveModificationTime(existing, incoming.IsDeleted, updatedEntity.LastModified);
            UpdateEntityFields(updatedEntity, existing);
            existing.Title = incoming.Title ?? existing.Title;
            if (incoming.Tags is not null)
                existing.Tags = [.. incoming.Tags];
        }
        var backfilled = !shouldUpdate && BackfillMissingMetadata(existing, incoming.Tags, incoming.Title);
        if (shouldUpdate || backfilled)
        {
            await SaveHistoryAsync(existing, token);
            await NotifyProfileChangeAsync(existing);
            if (shouldUpdate)
                await DeleteProfileDataIfNeed(existing, token);
        }

        return HistoryRecordDto.FromEntity(existing);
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

    private async Task EnsureExistingRecordData(
        HistoryRecordEntity existing, string? incomingTransferDataHash,
        Stream? transferFileStream, CancellationToken token)
    {
        if (!AttachmentPathsAreLocal(existing))
            throw new HistoryTransferDataException("Invalid stored attachment path.");

        if (transferFileStream is not null)
        {
            await SaveTransferDataAsync(existing, incomingTransferDataHash, transferFileStream, addsRecord: true, token);
            return;
        }

        var existingProfile = existing.ToProfile(_profileEnv.GetUserHistoryDir(existing.UserId));
        if (await existingProfile.IsLocalDataValid(true, token) is false)
        {
            throw new ArgumentException("Needs tranfer data.");
        }
        await _usage.CheckNewRecordAsync(existing.UserId, token);
    }

    private async Task<HistoryRecordDto> AddNewRecordDto(
        string userId, HistoryRecordDto incoming, string? declaredTransferDataHash,
        Stream? transferFileStream, CancellationToken token)
    {
        var entity = incoming.ToEntity(userId);

        if (transferFileStream != null)
        {
            await SaveTransferDataAsync(entity, declaredTransferDataHash, transferFileStream, !entity.IsDeleted, token);
        }
        else
        {
            entity.TransferDataHash = null;
            var profile = entity.ToProfile(_profileEnv.GetUserHistoryDir(userId));
            if (!await profile.IsLocalDataValid(false, token))
            {
                throw new ArgumentException("Local data is missing or does not match the profile hash.");
            }
            if (!entity.IsDeleted)
                await _usage.CheckNewRecordAsync(userId, token);
        }

        await _dbContext.HistoryRecords.AddAsync(entity, token);
        await SaveHistoryAsync(entity, token);
        await NotifyProfileChangeAsync(entity);
        await DeleteProfileDataIfNeed(entity, token);
        return HistoryRecordDto.FromEntity(entity);
    }

    private static void UpdateEntityFields(HistoryRecordEntity srcEntity, HistoryRecordEntity dstEntity)
    {
        dstEntity.CreateTime = srcEntity.CreateTime;
        dstEntity.LastAccessed = srcEntity.LastAccessed;
        dstEntity.LastModified = srcEntity.LastModified;
        dstEntity.Stared = srcEntity.Stared;
        dstEntity.Pinned = srcEntity.Pinned;
        dstEntity.Version = srcEntity.Version;
        dstEntity.IsDeleted = srcEntity.IsDeleted;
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
        var profile = entity.ToProfile(historyDir);
        if (profile is FileProfile file
            && (file.FileName is "" or "." or ".." || Path.GetFileName(file.FileName) != file.FileName))
            throw new HistoryTransferDataException("Invalid history attachment name.");

        var name = Path.GetFileName(profile.GetTransferDataSavePath(historyDir))
            ?? throw new HistoryTransferDataException("Profile does not support transfer data.");

        // Keep validation and extraction away from existing attachments, including on restore.
        using var upload = _uploads.BeginUpload(entity.UserId);
        var path = upload.CreateDataPath(name);
        await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            await HistoryStorageUsage.CopyAsync(UploadUsage, entity.UserId, path, transferFileStream, fs, token);

        try
        {
            var hash = await Utility.VerifyFileSHA256(path, declaredTransferDataHash, token);
            var extractedBytes = await SetTransferDataAsync(entity.UserId, profile, new FileHashInfo(path, hash), token);
            var verifiedHash = profile.TransferDataHash
                ?? throw new HistoryTransferDataException("Verified transfer data has no SHA-256 hash.");

            var directory = Profile.QueryGetWorkingDir(historyDir, profile.Type, await profile.GetHash(token));
            using var change = _usage.Track(entity.UserId, directory, token, path);
            await _usage.CheckUploadAsync(entity.UserId, profile, directory, path, extractedBytes, addsRecord, token);
            profile.MoveTransferData(historyDir);
            var persistentInfo = await profile.Persist(historyDir, token);
            UpdateEntityLocalData(entity, persistentInfo, verifiedHash);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            throw new HistoryTransferDataException("History transfer data failed validation.", ex);
        }
    }

    private Task<int> SaveHistoryAsync(HistoryRecordEntity record, CancellationToken token) =>
        record.IsDeleted ? SaveDeletionsAsync(record.UserId, [record], token) : _dbContext.SaveChangesAsync(token);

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

        public Task<int> SaveChangesAsync(CancellationToken token) =>
            service.SaveDeletionsAsync(policy.UserId, _batch, token, skipped: _skipped);

        public async Task OnRecordDeletedAsync(HistoryRecordEntity entity, CancellationToken token)
        {
            if (_skipped.Contains(entity.ID))
                return;

            token.ThrowIfCancellationRequested();
            await service.NotifyProfileChangeAsync(entity);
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
