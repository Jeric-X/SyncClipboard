using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Server.Core.Utilities.History;
using SyncClipboard.Shared.Utilities;
using Microsoft.AspNetCore.SignalR;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Exceptions;
using System.Linq.Expressions;

namespace SyncClipboard.Server.Core.Services.History;

public class HistoryService
{
    public const string HARD_CODED_USER_ID = "default_user";

    private readonly ILogger<HistoryService>? _logger;
    private readonly PendingUploadStore _uploads;
    private readonly CurrentClipboardStore? _clipboard;
    private readonly ServerDbContext _dbContext;
    private readonly IProfileEnv _profileEnv;
    private readonly IHubContext<SyncClipboardHub, ISyncClipboardClient> _hubContext;
    private static readonly SemaphoreSlim _processSem = new(1, 1);
    private readonly SemaphoreSlim _sem;

    public HistoryService(ServerDbContext dbContext,
        IProfileEnv profileEnv,
        IHubContext<SyncClipboardHub, ISyncClipboardClient> hubContext,
        ILogger<HistoryService>? logger = null,
        PendingUploadStore? uploads = null,
        CurrentClipboardStore? clipboard = null)
    {
        _clipboard = clipboard;
        _uploads = uploads ?? new PendingUploadStore(profileEnv);
        _logger = logger;
        _dbContext = dbContext;
        _profileEnv = profileEnv;
        _sem = _dbContext.Database.IsSqlite() ? _processSem : new SemaphoreSlim(1, 1);
        _hubContext = hubContext;
    }

    // Match the lock order of PUT SyncClipboard.json so a concurrent upload cannot
    // republish a deleted attachment between the history write and the JSON replacement.
    private async Task<ScopeGuard> LockHistoryChangeAsync(string userId, bool mayDelete, CancellationToken token)
    {
        var update = mayDelete && _clipboard is not null ? await _clipboard.LockUpdateAsync(userId, token) : null;
        try
        {
            await _sem.WaitAsync(token);
        }
        catch
        {
            update?.Dispose();
            throw;
        }

        return new ScopeGuard(() =>
        {
            _sem.Release();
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

        if (existing.IsDeleted && dto.IsDelete is false
            && (!AttachmentPathsAreLocal(existing)
                || !await existing.ToProfile(_profileEnv.GetUserHistoryDir(existing.UserId)).IsDataComplete(false, token)))
            return null;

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

        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

        var query = ApplyTagFilter(RecordsFor(userId), tags, onlyUntagged);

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
        if (transferData is not null)
        {
            try
            {
                await profile.SetTransferData(transferData, true, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                throw new HistoryTransferDataException("Hash is not match data.", ex);
            }
        }

        using var extraction = transferData is not null && profile is GroupProfile group
            ? new ScopeGuard(group.DiscardPendingExtraction) : null;

        // Orphan cleanup must not see the new directory before the record is saved.
        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

        try
        {
            if (transferData is not null)
                profile.MoveTransferData(historyDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new HistoryTransferDataException("Cannot move the uploaded attachment.", ex);
        }

        var entity = await profile.ToHistoryEntity(historyDir, userId, token);
        var type = profile.Type;
        var hash = await profile.GetHash(token);

        var existing = await Query(userId, type, hash, token);
        if (existing is not null)
        {
            existing.LastAccessed = DateTime.UtcNow;
            existing.IsDeleted = false;
            existing.LastModified = DateTime.UtcNow;
            existing.TransferDataFile = entity.TransferDataFile;
            existing.TransferDataHash = entity.TransferDataHash;
            existing.FilePaths = entity.FilePaths;
            existing.Version++;
            await _dbContext.SaveChangesAsync(token);
            await NotifyProfileChangeAsync(existing);
            return;
        }

        await _dbContext.HistoryRecords.AddAsync(entity, token);
        await _dbContext.SaveChangesAsync(token);
        await NotifyProfileChangeAsync(entity);
    }

    public async Task<string?> GetRecentTransferFile(string userId, string fileName, CancellationToken token = default)
    {
        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        var directory = _profileEnv.GetUserHistoryDir(userId);
        return RecordsFor(userId)
            .Where(r => !r.IsDeleted)
            .OrderByDescending(r => r.LastAccessed)
            .AsEnumerable()
            .Where(r => Path.GetFileName(r.TransferDataFile) == fileName && AttachmentPathsAreLocal(r))
            .Select(r => Profile.GetFullPath(directory, r.Type, r.Hash, r.TransferDataFile))
            .FirstOrDefault(File.Exists);
    }

    public async Task<FileHashInfo?> GetTransferDataByProfileId(
        string userId, string profileId, CancellationToken token = default)
    {
        if (!Profile.ParseProfileId(profileId, out var type, out var hash) || string.IsNullOrEmpty(hash))
        {
            return null;
        }

        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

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
        var transferData = await profile.PrepareTransferData(historyDir, token);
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

    private Task<HistoryRecordEntity?> Query(string userId, ProfileType type, string hash, CancellationToken token) =>
        RecordsFor(userId).FirstOrDefaultAsync(
            r => r.Type == type && EF.Functions.Collate(r.Hash, "NOCASE") == hash, token);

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
        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

        var entity = await Query(userId, type, hash, token);
        if (entity is null)
        {
            return null;
        }

        return HistoryRecordDto.FromEntity(entity);
    }

    public async Task<Profile?> GetExistingProfileAsync(string userId, ProfileType type, string hash, CancellationToken token = default)
    {
        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

        var entity = await Query(userId, type, hash, token);
        if (entity is null || entity.IsDeleted || !AttachmentPathsAreLocal(entity))
        {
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
            await SaveTransferDataAsync(existing, incomingTransferDataHash, transferFileStream, token);
            return;
        }

        var existingProfile = existing.ToProfile(_profileEnv.GetUserHistoryDir(existing.UserId));
        if (await existingProfile.IsLocalDataValid(true, token) is false)
        {
            throw new ArgumentException("Needs tranfer data.");
        }
    }

    private async Task<HistoryRecordDto> AddNewRecordDto(
        string userId, HistoryRecordDto incoming, string? declaredTransferDataHash,
        Stream? transferFileStream, CancellationToken token)
    {
        var entity = incoming.ToEntity(userId);

        if (transferFileStream != null)
        {
            await SaveTransferDataAsync(entity, declaredTransferDataHash, transferFileStream, token);
        }
        else
        {
            entity.TransferDataHash = null;
            var profile = entity.ToProfile(_profileEnv.GetUserHistoryDir(userId));
            if (!await profile.IsLocalDataValid(false, token))
            {
                throw new ArgumentException("Local data is missing or does not match the profile hash.");
            }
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
        Stream transferFileStream, CancellationToken token)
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
            await transferFileStream.CopyToAsync(fs, token);

        try
        {
            var hash = await Utility.VerifyFileSHA256(path, declaredTransferDataHash, token);
            await profile.SetTransferData(new FileHashInfo(path, hash), true, token);
            var verifiedHash = profile.TransferDataHash
                ?? throw new HistoryTransferDataException("Verified transfer data has no SHA-256 hash.");
            token.ThrowIfCancellationRequested();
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

        await Task.Run(() =>
        {
            try
            {
                Directory.Delete(workingDir, true);
            }
            catch when (!token.IsCancellationRequested) { }
        }, token);
    }

    // public async Task Remove(string userId, ProfileType type, string hash, CancellationToken token = default)
    // {
    //     await _sem.WaitAsync(token);
    //     using var guard = new ScopeGuard(() => _sem.Release());

    //     var existing = await Query(userId, type, hash, token);
    //     if (existing is null)
    //     {
    //         return;
    //     }

    //     existing.IsDeleted = true;
    //     _dbContext.HistoryRecords.Remove(existing);
    //     await _dbContext.SaveChangesAsync(token);
    //     await DeleteProfileData(existing, token);
    // }

    public async Task RemoveOutOfDateDeletedRecords(CancellationToken token = default)
    {
        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

        var cutoff = DateTime.UtcNow.AddDays(-30);
        var expired = _dbContext.HistoryRecords.Where(r => r.IsDeleted && r.LastModified < cutoff);
        expired = expired.Where(r => _dbContext.UserHistorySettings.Any(s => s.UserId == r.UserId));
        await expired.ExecuteDeleteAsync(token);
    }

    public async Task ApplyRetentionPoliciesAsync(CancellationToken token = default)
    {
        var policies = await _dbContext.UserHistorySettings.AsNoTracking().ToListAsync(token);

        foreach (var policy in policies)
        {
            var cleanup = new HistoryManagerHelper<HistoryRecordEntity, DateTime>(new CleanupRepository(this, policy));
            // A legacy retention period can extend beyond the earliest representable timestamp.
            if (policy.HistoryRetentionMinutes <= DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute)
                await cleanup.RemoveExpiredInBatchesAsync(token);
            await cleanup.SetRecordsMaxCount(policy.MaxSavedHistoryCount, token);
        }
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

    private async Task<ProfileDto?> ReadCurrentForCleanupAsync(string userId, CancellationToken token)
    {
        if (_clipboard is null)
            return null;

        try
        {
            return await _clipboard.ReadAsync(userId, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            _logger?.LogWarning(ex, "Cannot read the current clipboard. Continuing history cleanup for {UserId}.", userId);
            return null;
        }
    }

    private async Task<int> SaveDeletionsAsync(string userId, IReadOnlyCollection<HistoryRecordEntity> records,
        CancellationToken token, bool clearAll = false, HashSet<int>? skipped = null)
    {
        if (_clipboard is null)
            return await _dbContext.SaveChangesAsync(token);

        HistoryRecordEntity? attachment = null;
        if (!clearAll)
        {
            var current = await ReadCurrentForCleanupAsync(userId, token);
            if (current is not { HasData: true })
                return await _dbContext.SaveChangesAsync(token);

            attachment = records.FirstOrDefault(r => r.Type == current.Type
                && string.Equals(r.Hash, current.Hash, StringComparison.OrdinalIgnoreCase));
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

            await service.NotifyProfileChangeAsync(entity);
            await service.DeleteProfileDataIfNeed(entity, token);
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

    internal long GetHistoryFileBytes(string userId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = new DirectoryInfo(_profileEnv.GetUserHistoryDir(userId));
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return 0;

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        long bytes = 0;
        try
        {
            foreach (var file in directory.EnumerateFiles("*", options))
            {
                token.ThrowIfCancellationRequested();
                bytes += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Cannot read all history file sizes for {UserId}.", userId);
        }
        return bytes;
    }

    internal async Task<long> GetInstanceHistoryFileBytesAsync(CancellationToken token)
    {
        var userIds = await _dbContext.Users.Select(user => user.UserId).ToListAsync(token);
        return userIds.Sum(id => GetHistoryFileBytes(id, token));
    }

    public async Task<HistoryStatisticsDto> GetStatisticsAsync(string userId, CancellationToken token = default)
    {
        await _sem.WaitAsync(token);
        using var guard = new ScopeGuard(() => _sem.Release());

        var records = await RecordsFor(userId).Select(r => new { r.Stared, r.IsDeleted }).ToListAsync(token);
        var totalCount = records.Count;
        var starredCount = records.Count(r => r.Stared);
        var deletedCount = records.Count(r => r.IsDeleted);
        var activeCount = totalCount - deletedCount;
        var totalFileSizeBytes = GetHistoryFileBytes(userId, token);

        // 转换为MB，保留两位小数
        double totalFileSizeMB = totalFileSizeBytes / (1024.0 * 1024.0);
        totalFileSizeMB = Math.Round(totalFileSizeMB, 2);

        // 如果不是0但是显示为0，则显示为0.01
        if (totalFileSizeBytes > 0 && totalFileSizeMB == 0)
        {
            totalFileSizeMB = 0.01;
        }

        return new HistoryStatisticsDto
        {
            TotalCount = totalCount,
            StarredCount = starredCount,
            DeletedCount = deletedCount,
            ActiveCount = activeCount,
            TotalFileSizeMB = totalFileSizeMB
        };
    }

    public async Task CleanOrphanedFolders(CancellationToken token = default)
    {
        var users = await _dbContext.UserHistorySettings.Select(row => row.UserId).ToListAsync(token);
        foreach (var userId in users)
        {
            token.ThrowIfCancellationRequested();
            var root = _profileEnv.GetUserHistoryDir(userId);
            if (!Directory.Exists(root))
                continue;

            await _sem.WaitAsync(token);
            using var guard = new ScopeGuard(() => _sem.Release());
            var active = await RecordsFor(userId)
                .Where(r => !r.IsDeleted)
                .Select(r => Profile.GetWorkingDirName(r.Type, r.Hash))
                .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, token);
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(root))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(directory);
                    var parts = name.Split('_', 2);
                    if (parts.Length == 2 && Enum.TryParse<ProfileType>(parts[0], out _) && !active.Contains(name))
                        DeleteOrphanedFolder(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Cannot enumerate history directories under {Root}.", root);
            }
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
