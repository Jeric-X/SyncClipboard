using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Data.Sqlite;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.Exceptions;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Models;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Shared.Profiles.Models;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Test.Server.History;

[TestClass]
public class HistoryTransferDataHashTests
{
    public TestContext TestContext { get; set; } = null!;

    private sealed class UploadProfile(HistoryService service) : FileProfile(null, "upload.bin")
    {
        public Task Cleanup { get; private set; } = null!;

        public override Task<ProfilePersistentInfo> Persist(string persistentDir, CancellationToken token)
        {
            Cleanup = service.CleanOrphanedFolders(HistoryService.HARD_CODED_USER_ID, token);
            return base.Persist(persistentDir, token);
        }
    }

    private sealed class GroupUpload(ProfileDto dto, HistoryService reader) : GroupProfile(dto)
    {
        public override async Task SetTransferData(FileHashInfo file, bool verify, CancellationToken token)
        {
            // A second request must be able to list history while the upload is being prepared.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await reader.GetListAsync(HistoryService.HARD_CODED_USER_ID, 1, 10, token: timeout.Token);
            await base.SetTransferData(file, verify, token);
        }
    }

    [TestMethod]
    public async Task GroupUpload_AllowsHistoryQueriesDuringPreparation()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var source = Path.Combine(fixture.RootDirectory, "source.txt");
        await File.WriteAllTextAsync(source, "group attachment", token);
        var group = new GroupProfile([source]);
        var transfer = await group.PrepareTransferData(Path.Combine(fixture.RootDirectory, "client"), token);
        Assert.IsNotNull(transfer);
        var options = new DbContextOptionsBuilder<ServerDbContext>()
            .UseSqlite(fixture.DbContext.Database.GetConnectionString()).Options;
        await using var db = new ServerDbContext(options, fixture.ServerEnv);
        var reader = new HistoryService(db, fixture.ServerEnv, new TestHubContext());
        var upload = new GroupUpload(await group.ToProfileDto(token), reader);
        const string user = HistoryService.HARD_CODED_USER_ID;

        await fixture.Service.AddProfile(user, upload, token, transfer);

        var id = Profile.GetProfileId(upload.Type, await upload.GetHash(token));
        var saved = await reader.GetTransferDataByProfileId(user, id, token);
        Assert.IsNotNull(saved);
        Assert.AreEqual(transfer.Hash, saved.Hash);
    }

    [TestMethod]
    public async Task OrphanCleanup_DuringUploadKeepsTheSavedAttachment()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        const string user = HistoryService.HARD_CODED_USER_ID;
        var service = await fixture.CreateCleanupServiceAsync(token);
        var path = Path.Combine(fixture.RootDirectory, "upload.bin");
        await File.WriteAllTextAsync(path, "attachment", token);
        var transfer = new FileHashInfo(path, await Utility.CalculateFileSHA256(path, token));
        var profile = new UploadProfile(service);

        await service.AddProfile(user, profile, token, transfer);
        await profile.Cleanup;

        var id = Profile.GetProfileId(profile.Type, await profile.GetHash(token));
        var saved = await service.GetTransferDataByProfileId(user, id, token);
        Assert.IsNotNull(saved);
        Assert.AreEqual("attachment", await File.ReadAllTextAsync(saved.Path, token));
    }

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task OrphanCleanup_ContinuesAfterDirectoryPermissionFailure()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Unix directory permissions.");
            return;
        }

        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        const string user = HistoryService.HARD_CODED_USER_ID;
        var service = await fixture.CreateCleanupServiceAsync(token);
        var root = fixture.ServerEnv.GetUserHistoryDir(user);
        var blocked = Profile.CreateWorkingDir(root, ProfileType.File, "BLOCKED");
        var other = Profile.CreateWorkingDir(root, ProfileType.File, "OTHER");
        await File.WriteAllTextAsync(Path.Combine(blocked, "keep"), "busy", token);
        var mode = File.GetUnixFileMode(blocked);
        try
        {
            File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await service.CleanOrphanedFolders(user, token);
            if (!Directory.Exists(blocked))
                Assert.Inconclusive("Process can bypass directory permissions.");
            Assert.IsFalse(Directory.Exists(other));
        }
        finally
        {
            if (Directory.Exists(blocked))
                File.SetUnixFileMode(blocked, mode);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AddRecordDto_InlineTextWithoutFileRequiresMatchingHash(bool matchingHash)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        const string text = "inline history text";
        var actualHash = await Utility.CalculateSHA256(text, token);
        var dto = new HistoryRecordDto
        {
            Type = ProfileType.Text,
            Text = text,
            Hash = matchingHash ? actualHash.ToLowerInvariant() : new string('A', 64),
            Size = text.Length,
            HasData = false,
        };

        if (!matchingHash)
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(
                () => fixture.Service.AddRecordDto("user", dto, null, null, token));
            Assert.AreEqual(0, await fixture.DbContext.HistoryRecords.CountAsync(token));
            return;
        }

        var result = await fixture.Service.AddRecordDto("user", dto, null, null, token);
        var entity = await fixture.DbContext.HistoryRecords.SingleAsync(token);

        Assert.AreEqual(text, entity.Text);
        Assert.IsTrue(Utility.SHA256Same(actualHash, entity.Hash));
        Assert.IsTrue(Utility.SHA256Same(actualHash, result.Hash));
        Assert.IsNull(entity.TransferDataHash);
    }

    [TestMethod]
    public async Task AddRecordDto_GroupWithMatchingArchiveHashStillRequiresSemanticValidation()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var archivePath = Path.Combine(fixture.RootDirectory, "invalid-group.zip");
        await CreateArchiveAsync(archivePath, "unexpected.txt", "unexpected", token);
        var transferDataHash = await Utility.CalculateFileSHA256(archivePath, token);
        var dto = CreateGroupDto(new string('A', 64));

        await using var stream = File.OpenRead(archivePath);
        await Assert.ThrowsExactlyAsync<HistoryTransferDataException>(
            () => fixture.Service.AddRecordDto("user", dto, transferDataHash, stream, token));

        Assert.AreEqual(0, await fixture.DbContext.HistoryRecords.CountAsync(token));
    }

    [TestMethod]
    public async Task AddRecordDto_RejectsDeclaredHashThatDoesNotMatchRequestBody()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var archivePath = Path.Combine(fixture.RootDirectory, "mismatched-group.zip");
        await CreateArchiveAsync(archivePath, "unexpected.txt", "unexpected", token);
        var dto = CreateGroupDto(new string('A', 64));

        await using var stream = File.OpenRead(archivePath);
        await Assert.ThrowsExactlyAsync<HistoryTransferDataException>(
            () => fixture.Service.AddRecordDto("user", dto, new string('B', 64), stream, token));

        Assert.AreEqual(0, await fixture.DbContext.HistoryRecords.CountAsync(token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AddRecordDto_RejectedUploadPreservesExistingExtractionDirectory(bool mismatchedTransferHash)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var dto = CreateGroupDto(new string('A', 64));
        var existing = dto.ToEntity("user");
        existing.IsDeleted = true;
        existing.TransferDataFile = "data.zip";
        fixture.DbContext.HistoryRecords.Add(existing);
        await fixture.DbContext.SaveChangesAsync(token);

        var workingDir = Profile.CreateWorkingDir(fixture.ServerEnv.GetUserHistoryDir("user"), dto.Type, dto.Hash);
        var uploadPath = Path.Combine(workingDir, existing.TransferDataFile);
        var oldExtractDir = uploadPath[..^4];
        Directory.CreateDirectory(oldExtractDir);
        var sentinelPath = Path.Combine(oldExtractDir, "keep.txt");
        await File.WriteAllTextAsync(sentinelPath, "existing content", token);
        var archivePath = Path.Combine(fixture.RootDirectory, "incoming.zip");
        await CreateArchiveAsync(archivePath, "unexpected.txt", "unexpected", token);
        var declaredHash = mismatchedTransferHash
            ? new string('B', 64)
            : await Utility.CalculateFileSHA256(archivePath, token);

        await using var stream = File.OpenRead(archivePath);
        await Assert.ThrowsExactlyAsync<HistoryTransferDataException>(
            () => fixture.Service.AddRecordDto("user", dto, declaredHash, stream, token));

        Assert.AreEqual("existing content", await File.ReadAllTextAsync(sentinelPath, token));
        Assert.IsFalse(File.Exists(uploadPath));
        CollectionAssert.AreEqual(new[] { oldExtractDir }, Directory.GetDirectories(workingDir));
        Assert.IsTrue(existing.IsDeleted);
        Assert.AreEqual(1, await fixture.DbContext.HistoryRecords.CountAsync(token));
    }

    [TestMethod]
    public async Task AddRecordDto_ValidGroupPersistsServerCalculatedArchiveHash()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var sourceFile = Path.Combine(fixture.RootDirectory, "source.txt");
        await File.WriteAllTextAsync(sourceFile, "content", token);
        var sourceProfile = new GroupProfile([sourceFile]);
        var archivePath = (await sourceProfile.PrepareTransferData(
            Path.Combine(fixture.RootDirectory, "client"), token))?.Path;
        Assert.IsNotNull(archivePath);

        var transferDataHash = await Utility.CalculateFileSHA256(archivePath, token);
        var dto = CreateGroupDto(await sourceProfile.GetHash(token));
        await using var stream = File.OpenRead(archivePath);

        await fixture.Service.AddRecordDto("user", dto, transferDataHash, stream, token);
        var entity = await fixture.DbContext.HistoryRecords.SingleAsync(token);

        Assert.AreEqual(transferDataHash, entity.TransferDataHash);
        Assert.IsFalse(string.IsNullOrEmpty(entity.TransferDataFile));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task AddRecordDto_ExistingDataOnlyAcceptsVerifiedReplacementWhenDeleted(bool deleted, bool invalidHash)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var sourceFile = Path.Combine(fixture.RootDirectory, "existing.txt");
        await File.WriteAllTextAsync(sourceFile, "content", token);
        var sourceProfile = new GroupProfile([sourceFile]);
        var archivePath = (await sourceProfile.PrepareTransferData(Path.Combine(fixture.RootDirectory, "client"), token))?.Path;
        Assert.IsNotNull(archivePath);
        var hash = sourceProfile.TransferDataHash!;
        var dto = CreateGroupDto(await sourceProfile.GetHash(token));
        await using (var first = File.OpenRead(archivePath))
            await fixture.Service.AddRecordDto("user", dto, hash, first, token);

        var existing = await fixture.DbContext.HistoryRecords.SingleAsync(token);
        existing.IsDeleted = deleted;
        await fixture.DbContext.SaveChangesAsync(token);
        Assert.IsTrue(await existing.ToProfile(fixture.ServerEnv.GetUserHistoryDir("user")).IsLocalDataValid(false, token));

        await using var stream = File.OpenRead(archivePath);
        if (deleted && invalidHash)
        {
            await Assert.ThrowsExactlyAsync<HistoryTransferDataException>(
                () => fixture.Service.AddRecordDto("user", dto, new string('A', 64), stream, token));
            Assert.IsTrue(existing.IsDeleted);
        }
        else
        {
            // 未删除的重复记录忽略上传内容；已删除记录必须接收并验证新文件。
            var result = await fixture.Service.AddRecordDto("user", dto, deleted ? hash : new string('A', 64), stream, token);
            Assert.IsFalse(result.IsDeleted);
            Assert.AreEqual(hash, existing.TransferDataHash);
            Assert.AreEqual(deleted ? stream.Length : 0, stream.Position);
            Assert.IsTrue(await existing.ToProfile(fixture.ServerEnv.GetUserHistoryDir("user")).IsLocalDataValid(false, token));
        }
        Assert.AreEqual(1, await fixture.DbContext.HistoryRecords.CountAsync(token));
    }

    [TestMethod]
    public async Task AddRecordDto_ResurrectedGroupUsesIncomingArchiveHash()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var sourceFile = Path.Combine(fixture.RootDirectory, "resurrect-source.txt");
        await File.WriteAllTextAsync(sourceFile, "resurrect", token);
        var sourceProfile = new GroupProfile([sourceFile]);
        var archivePath = (await sourceProfile.PrepareTransferData(
            Path.Combine(fixture.RootDirectory, "resurrect-client"), token))?.Path;
        Assert.IsNotNull(archivePath);
        var incomingTransferDataHash = await Utility.CalculateFileSHA256(archivePath, token);
        var dto = CreateGroupDto(await sourceProfile.GetHash(token));
        var existing = dto.ToEntity("user");
        existing.IsDeleted = true;
        existing.TransferDataFile = "deleted.zip";
        existing.TransferDataHash = new string('A', 64);
        fixture.DbContext.HistoryRecords.Add(existing);
        await fixture.DbContext.SaveChangesAsync(token);

        await using var stream = File.OpenRead(archivePath);
        var result = await fixture.Service.AddRecordDto("user", dto, incomingTransferDataHash, stream, token);

        Assert.IsFalse(result.IsDeleted);
        Assert.AreEqual(incomingTransferDataHash, existing.TransferDataHash);
    }

    [TestMethod]
    public async Task GetTransferData_KnownArchiveHashSkipsGroupSemanticValidationButRejectsByteChanges()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var profileHash = new string('B', 64);
        var workingDirectory = Profile.CreateWorkingDir(fixture.ServerEnv.GetUserHistoryDir("user"), ProfileType.Group, profileHash);
        var archivePath = Path.Combine(workingDirectory, "verified.zip");
        await CreateArchiveAsync(archivePath, "different.txt", "different", token);
        var transferDataHash = await Utility.CalculateFileSHA256(archivePath, token);
        fixture.DbContext.HistoryRecords.Add(new HistoryRecordEntity
        {
            UserId = "user",
            Type = ProfileType.Group,
            Hash = profileHash,
            TransferDataFile = Path.GetFileName(archivePath),
            TransferDataHash = transferDataHash,
        });
        await fixture.DbContext.SaveChangesAsync(token);

        var result = await fixture.Service.GetTransferDataByProfileId(
            "user", Profile.GetProfileId(ProfileType.Group, profileHash), token);
        Assert.AreEqual(archivePath, result?.Path);
        Assert.AreEqual(transferDataHash, result?.Hash);

        await File.WriteAllTextAsync(archivePath, "changed", token);
        await Assert.ThrowsExactlyAsync<HistoryTransferDataException>(
            () => fixture.Service.GetTransferDataByProfileId(
                "user", Profile.GetProfileId(ProfileType.Group, profileHash), token));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("corrupted")]
    [DataRow("unreadable")]
    public async Task GetTransferData_UnavailableGroupArchiveIsRegeneratedFromExtractedFiles(string archiveState)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var sourceFile = Path.Combine(fixture.RootDirectory, "regenerate-source.txt");
        await File.WriteAllTextAsync(sourceFile, "regenerate", token);
        var sourceProfile = new GroupProfile([sourceFile]);
        var archivePath = (await sourceProfile.PrepareTransferData(
            Path.Combine(fixture.RootDirectory, "regenerate-client"), token))?.Path;
        Assert.IsNotNull(archivePath);
        var transferDataHash = await Utility.CalculateFileSHA256(archivePath, token);
        var dto = CreateGroupDto(await sourceProfile.GetHash(token));
        await using (var stream = File.OpenRead(archivePath))
        {
            await fixture.Service.AddRecordDto("user", dto, transferDataHash, stream, token);
        }

        var entity = await fixture.DbContext.HistoryRecords.SingleAsync(token);
        var storedArchivePath = Profile.GetFullPath(
            fixture.ServerEnv.GetUserHistoryDir("user"), entity.Type, entity.Hash, entity.TransferDataFile);
        Assert.IsNotNull(storedArchivePath);
        if (archiveState == "missing")
            File.Delete(storedArchivePath);
        else if (archiveState == "corrupted")
            await File.WriteAllTextAsync(storedArchivePath, "corrupted", token);
        await using var lockedArchive = archiveState == "unreadable"
            ? new FileStream(storedArchivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            : null;

        var regenerated = await fixture.Service.GetTransferDataByProfileId(
            "user", Profile.GetProfileId(ProfileType.Group, entity.Hash), token);

        Assert.IsNotNull(regenerated);
        if (archiveState == "unreadable")
            Assert.AreNotEqual(storedArchivePath, regenerated.Path);
        Assert.IsTrue(File.Exists(regenerated.Path));
        Assert.AreEqual(await Utility.CalculateFileSHA256(regenerated.Path, token), regenerated.Hash);
        Assert.AreEqual(regenerated.Hash, entity.TransferDataHash);
        // ZIP entry timestamps can change on regeneration even when the file content is identical.
        using var regeneratedArchive = ZipFile.OpenRead(regenerated.Path);
        Assert.HasCount(1, regeneratedArchive.Entries);
        var entry = regeneratedArchive.Entries.Single();
        Assert.AreEqual(Path.GetFileName(sourceFile), entry.FullName);
        using var reader = new StreamReader(entry.Open());
        Assert.AreEqual("regenerate", await reader.ReadToEndAsync(token));
    }

    [TestMethod]
    public async Task GetTransferData_ReturnsHashInResponseHeader()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var sourcePath = Path.Combine(fixture.RootDirectory, "file.bin");
        await File.WriteAllTextAsync(sourcePath, "content", token);
        var profileHash = await new FileProfile(sourcePath).GetHash(token);
        var workingDirectory = Profile.CreateWorkingDir(fixture.ServerEnv.GetHistoryPersistentDir(), ProfileType.File, profileHash);
        var filePath = Path.Combine(workingDirectory, "file.bin");
        await File.WriteAllTextAsync(filePath, "content", token);
        var transferDataHash = await Utility.CalculateFileSHA256(filePath, token);
        fixture.DbContext.HistoryRecords.Add(new HistoryRecordEntity
        {
            UserId = HistoryService.HARD_CODED_USER_ID,
            Type = ProfileType.File,
            Hash = profileHash,
            TransferDataFile = Path.GetFileName(filePath),
            TransferDataHash = transferDataHash,
        });
        await fixture.DbContext.SaveChangesAsync(token);
        var controller = new HistoryController(fixture.Service)
        {
            ControllerContext = HistoryControllerContext.Create(token)
        };

        var result = await controller.GetTransferData(Profile.GetProfileId(ProfileType.File, profileHash), token);

        Assert.AreEqual(
            transferDataHash, controller.Response.Headers[HistoryTransferDataHeaders.TransferDataHash].ToString());
        Assert.IsInstanceOfType<FileStreamResult>(result);
        await ((FileStreamResult)result).FileStream.DisposeAsync();
    }

    [TestMethod]
    public async Task PutSyncProfile_InvalidInlineTextDoesNotPersistOrPublish()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var hubContext = new TestHubContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = fixture.CreateController(hubContext, cache, token);
        var profilePath = Path.Combine(fixture.ServerEnv.GetUserDir(HistoryService.HARD_CODED_USER_ID), "SyncClipboard.json");
        var dto = new ProfileDto
        {
            Type = ProfileType.Text,
            Hash = await Utility.CalculateSHA256("original", token),
            Text = "altered",
            HasData = false,
        };

        var result = await controller.PutSyncProfile(dto, token);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(0, await fixture.DbContext.HistoryRecords.CountAsync(token));
        Assert.IsNull(hubContext.Client.LastProfile);
        Assert.IsFalse(cache.TryGetValue(profilePath, out _));
        Assert.IsFalse(File.Exists(profilePath));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PutSyncProfile_ValidInlineTextPersistsAndPublishes(bool omitHash)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var hubContext = new TestHubContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = fixture.CreateController(hubContext, cache, token);
        const string text = "inline text";
        var actualHash = await Utility.CalculateSHA256(text, token);
        var dto = new ProfileDto
        {
            Type = ProfileType.Text,
            Hash = omitHash ? string.Empty : actualHash.ToLowerInvariant(),
            Text = text,
            HasData = false,
        };

        var result = await controller.PutSyncProfile(dto, token);

        Assert.IsInstanceOfType<OkResult>(result);
        var entity = await fixture.DbContext.HistoryRecords.SingleAsync(token);
        Assert.AreEqual(text, entity.Text);
        Assert.IsTrue(Utility.SHA256Same(actualHash, entity.Hash));
        Assert.IsNull(entity.TransferDataHash);
        Assert.IsNotNull(hubContext.Client.LastProfile);
        Assert.AreEqual(text, hubContext.Client.LastProfile.Text);
        Assert.IsTrue(Utility.SHA256Same(actualHash, hubContext.Client.LastProfile.Hash));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task PutSyncProfile_AssignsServerSyncTimeToSavedAndPublishedProfile(bool existingProfile, bool suppliedTime)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var hubContext = new TestHubContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = fixture.CreateController(hubContext, cache, token);
        var profile = new TextProfile("sync time");
        if (existingProfile)
        {
            await fixture.Service.AddProfile(HistoryService.HARD_CODED_USER_ID, profile, token);
        }
        var dto = await profile.ToProfileDto(token);
        dto.SyncedAt = suppliedTime
            ? new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.FromHours(-7))
            : null;
        var before = DateTimeOffset.Now;

        var result = await controller.PutSyncProfile(dto, token);

        var after = DateTimeOffset.Now;
        Assert.IsInstanceOfType<OkResult>(result);
        var syncedAt = hubContext.Client.LastProfile?.SyncedAt;
        Assert.IsNotNull(syncedAt);
        Assert.IsTrue(syncedAt >= before && syncedAt <= after);
        Assert.AreEqual(TimeZoneInfo.Local.GetUtcOffset(syncedAt.Value), syncedAt.Value.Offset);

        var cachedResult = await controller.GetSyncProfile(token);
        var cached = (ProfileDto)((OkObjectResult)cachedResult.Result!).Value!;
        Assert.IsTrue(syncedAt.Value.EqualsExact(cached.SyncedAt!.Value));

        // A fresh cache exercises the persisted JSON, as after a server restart.
        using var freshCache = new MemoryCache(new MemoryCacheOptions());
        var restarted = fixture.CreateController(hubContext, freshCache, token);
        var savedResult = await restarted.GetSyncProfile(token);
        var saved = (ProfileDto)((OkObjectResult)savedResult.Result!).Value!;
        Assert.IsTrue(syncedAt.Value.EqualsExact(saved.SyncedAt!.Value));
    }

    private sealed class UploadClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class PausedUpload(byte[] bytes) : MemoryStream(bytes)
    {
        public TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken token)
        {
            await base.CopyToAsync(destination, bufferSize, token);
            Written.SetResult();
            await Finish.Task.WaitAsync(token);
        }
    }

    private static async Task<ProfileDto> UploadFile(
        SyncClipboardController controller, string content, CancellationToken token, string name = "same.bin")
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        using var body = new MemoryStream(bytes);
        controller.Request.Body = body;
        Assert.IsInstanceOfType<OkResult>(await controller.PutFileToFolder(name, token));
        return new ProfileDto
        {
            Type = ProfileType.File,
            DataName = name,
            HasData = true,
            TransferDataHash = await Utility.CalculateSHA256(bytes, token)
        };
    }

    private static async Task CheckDownload(
        TestFixture fixture, string userId, string content, string name, CancellationToken token)
    {
        var hash = await Utility.CalculateSHA256(content, token);
        var record = await fixture.DbContext.HistoryRecords.SingleAsync(
            r => r.UserId == userId && r.TransferDataHash == hash, token);
        Assert.AreEqual(name, record.Text);
        var history = new HistoryController(fixture.Service)
        {
            ControllerContext = HistoryControllerContext.Create(token, userId)
        };
        var result = await history.GetTransferData(Profile.GetProfileId(record.Type, record.Hash), token);
        Assert.IsInstanceOfType<FileStreamResult>(result);
        using var reader = new StreamReader(((FileStreamResult)result).FileStream);
        Assert.AreEqual(content, await reader.ReadToEndAsync(token));
    }

    [TestMethod]
    public async Task ConcurrentSameNameUploads_CommitByContentAndDownloadEachRecord()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var first = fixture.CreateController(new TestHubContext(), cache, token);
        var second = fixture.CreateController(new TestHubContext(), cache, token);
        using var body = new PausedUpload("first"u8.ToArray());
        first.Request.Body = body;
        var writing = first.PutFileToFolder("same.bin", token);
        await body.Written.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var other = await UploadFile(second, "second", token);
        var original = other with { TransferDataHash = (await Utility.CalculateSHA256("first", token)).ToLowerInvariant() };
        Assert.IsInstanceOfType<NotFoundObjectResult>(await second.PutSyncProfile(original, token));
        body.Finish.SetResult();
        Assert.IsInstanceOfType<OkResult>(await writing);

        var legacy = original with { TransferDataHash = null };
        Assert.IsInstanceOfType<ConflictObjectResult>(await first.PutSyncProfile(legacy, token));
        Assert.IsInstanceOfType<OkResult>(second.DeleteFileFolder(token));
        Assert.IsInstanceOfType<OkResult>(await first.PutSyncProfile(original, token));
        Assert.IsInstanceOfType<OkResult>(await second.PutSyncProfile(other, token));
        await CheckDownload(fixture, HistoryService.HARD_CODED_USER_ID, "first", "same.bin", token);
        await CheckDownload(fixture, HistoryService.HARD_CODED_USER_ID, "second", "same.bin", token);
    }

    [TestMethod]
    public async Task SameNameUploads_LeasedFileStillMakesLegacyRequestAmbiguous()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = fixture.CreateController(new TestHubContext(), cache, token);
        var first = await UploadFile(controller, "first", token);
        var second = await UploadFile(controller, "second", token);

        const string userId = HistoryService.HARD_CODED_USER_ID;
        using var lease = fixture.Uploads.Acquire(userId, "same.bin", first.TransferDataHash, token);
        Assert.IsNotNull(lease);
        var legacy = second with { TransferDataHash = null };
        Assert.IsInstanceOfType<ConflictObjectResult>(await controller.PutSyncProfile(legacy, token));
        Assert.IsInstanceOfType<NotFoundObjectResult>(await controller.PutSyncProfile(first, token));
        Assert.IsInstanceOfType<OkResult>(await controller.PutSyncProfile(second, token));
    }

    [TestMethod]
    [DataRow("same")]
    [DataRow("different")]
    public async Task SameNameUploads_OnlyUseAuthenticatedUsersFiles(string secondContent)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var first = fixture.CreateController(new TestHubContext(), cache, token, "First");
        var second = fixture.CreateController(new TestHubContext(), cache, token, "Second");
        var original = await UploadFile(first, "same", token);
        var legacy = original with { TransferDataHash = null };
        Assert.IsInstanceOfType<NotFoundObjectResult>(await second.PutSyncProfile(original, token));
        Assert.IsInstanceOfType<NotFoundObjectResult>(await second.PutSyncProfile(legacy, token));
        Assert.IsInstanceOfType<OkResult>(second.DeleteFileFolder(token));
        var other = await UploadFile(second, secondContent, token);
        if (secondContent != "same")
            Assert.IsInstanceOfType<NotFoundObjectResult>(await second.PutSyncProfile(original, token));

        Assert.IsInstanceOfType<OkResult>(await first.PutSyncProfile(legacy, token));
        Assert.IsInstanceOfType<NotFoundResult>(await second.GetFileFromFolder("same.bin", token));
        var record = await fixture.DbContext.HistoryRecords.SingleAsync(token);
        var history = new HistoryController(fixture.Service) { ControllerContext = second.ControllerContext };
        var id = Profile.GetProfileId(record.Type, record.Hash);
        Assert.IsInstanceOfType<NotFoundResult>(await history.GetTransferData(id, token));
        Assert.IsInstanceOfType<OkResult>(await second.PutSyncProfile(other, token));
        await CheckDownload(fixture, "First", "same", "same.bin", token);
        await CheckDownload(fixture, "Second", secondContent, "same.bin", token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RestartedStore_RequiresOriginalNameAndUnmodifiedBytes(bool corrupt)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var hub = new TestHubContext();
        var controller = fixture.CreateController(hub, cache, token);
        var dto = await UploadFile(controller, "content", token, "附件.bin");
        var restarted = new SyncClipboardController(hub, new CurrentClipboardStore(fixture.ServerEnv, cache),
            new PendingUploadStore(fixture.ServerEnv, fixture.Clock), fixture.Service)
        {
            ControllerContext = HistoryControllerContext.Create(token)
        };
        var renamed = dto with { DataName = "other.bin" };
        Assert.IsInstanceOfType<NotFoundObjectResult>(await restarted.PutSyncProfile(renamed, token));
        var invalid = dto with { DataName = "../附件.bin" };
        Assert.IsInstanceOfType<BadRequestObjectResult>(await restarted.PutSyncProfile(invalid, token));
        if (corrupt)
        {
            var path = Directory.GetFiles(fixture.RootDirectory, "附件.bin", SearchOption.AllDirectories).Single();
            await File.WriteAllTextAsync(path, "changed", token);
            Assert.IsInstanceOfType<BadRequestObjectResult>(await restarted.PutSyncProfile(dto, token));
            Assert.IsNull(hub.Client.LastProfile);
            Assert.IsEmpty(fixture.DbContext.HistoryRecords);
            Assert.IsFalse(File.Exists(path));
            await UploadFile(restarted, "content", token, "附件.bin");
        }

        Assert.IsInstanceOfType<OkResult>(await restarted.PutSyncProfile(dto, token));
        await CheckDownload(fixture, HistoryService.HARD_CODED_USER_ID, "content", "附件.bin", token);
    }

    [TestMethod]
    public async Task MetadataNamedAttachment_SurvivesRestartAndOtherDamagedUploads()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var hub = new TestHubContext();
        var controller = fixture.CreateController(hub, cache, token);
        await UploadFile(controller, "broken", token, "info.json");
        var uploads = Path.Combine(fixture.ServerEnv.GetUserDir(HistoryService.HARD_CODED_USER_ID), "uploads");
        var damaged = Directory.GetDirectories(uploads).Single();
        await File.WriteAllTextAsync(Path.Combine(damaged, "info.json"), "{", token);

        const string content = """{"FileName":"other.bin"}""";
        var dto = await UploadFile(controller, content, token, "info.json");
        var restarted = new SyncClipboardController(hub, new CurrentClipboardStore(fixture.ServerEnv, cache),
            new PendingUploadStore(fixture.ServerEnv, fixture.Clock), fixture.Service)
        {
            ControllerContext = HistoryControllerContext.Create(token)
        };
        var legacy = dto with { TransferDataHash = null };
        Assert.IsInstanceOfType<OkResult>(await restarted.PutSyncProfile(legacy, token));
        await CheckDownload(fixture, HistoryService.HARD_CODED_USER_ID, content, "info.json", token);
        Assert.IsInstanceOfType<OkResult>(restarted.DeleteFileFolder(token));
        Assert.IsEmpty(Directory.EnumerateDirectories(uploads));
    }

    [TestMethod]
    public async Task FailedAndCanceledUploads_LeaveOtherPendingFilesIntact()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var first = fixture.CreateController(new TestHubContext(), cache, token);
        var second = fixture.CreateController(new TestHubContext(), cache, token);
        var dto = await UploadFile(first, "original", token);
        var rejected = await UploadFile(second, "rejected", token);
        var invalid = rejected with { Hash = new string('B', 64) };
        Assert.IsInstanceOfType<BadRequestObjectResult>(await second.PutSyncProfile(invalid, token));
        Assert.IsInstanceOfType<NotFoundObjectResult>(await second.PutSyncProfile(rejected, token));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var body = new PausedUpload("partial"u8.ToArray());
        second.Request.Body = body;
        var writing = second.PutFileToFolder("same.bin", cancel.Token);
        await body.Written.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => writing);
        Assert.IsInstanceOfType<OkResult>(await first.PutSyncProfile(dto with { TransferDataHash = null }, token));
        await CheckDownload(fixture, HistoryService.HARD_CODED_USER_ID, "original", "same.bin", token);
        Assert.AreEqual(1, Directory.GetFiles(fixture.RootDirectory, "same.bin", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public async Task PendingFiles_ExpireFiveMinutesAfterReceipt()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = fixture.CreateController(new TestHubContext(), cache, token);
        var old = await UploadFile(controller, "old", token);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(5).AddTicks(-1);
        var current = await UploadFile(controller, "current", token);
        var legacy = current with { TransferDataHash = null };
        Assert.IsInstanceOfType<ConflictObjectResult>(await controller.PutSyncProfile(legacy, token));

        fixture.Clock.Now = fixture.Clock.Now.AddTicks(1);
        Assert.IsInstanceOfType<NotFoundObjectResult>(await controller.PutSyncProfile(old, token));
        Assert.IsInstanceOfType<OkResult>(await controller.PutSyncProfile(legacy, token));
        await CheckDownload(fixture, HistoryService.HARD_CODED_USER_ID, "current", "same.bin", token);
    }

    [TestMethod]
    public async Task Cleanup_SkipsBusyUploadsAndOtherUsersAndRemovesExpiredFiles()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        const string userId = HistoryService.HARD_CODED_USER_ID;
        var first = fixture.CreateController(new TestHubContext(), cache, token);
        var second = fixture.CreateController(new TestHubContext(), cache, token, "Other");
        var busy = await UploadFile(first, "busy", token);
        await UploadFile(second, "other", token);
        await UploadFile(first, "expired", token, "expired.bin");
        using var body = new PausedUpload("writing"u8.ToArray());
        first.Request.Body = body;
        var writing = first.PutFileToFolder("writing.bin", token);
        await body.Written.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var lease = fixture.Uploads.Acquire(userId, "same.bin", busy.TransferDataHash, token);
        Assert.IsNotNull(lease);
        using (lease)
        {
            var files = Directory.GetFiles(fixture.ServerEnv.GetPersistentDir(), "*.bin", SearchOption.AllDirectories);
            fixture.Clock.Now = fixture.Clock.Now.AddMinutes(6);

            Assert.IsInstanceOfType<OkResult>(first.DeleteFileFolder(token));
            Assert.IsFalse(File.Exists(files.Single(path => Path.GetFileName(path) == "expired.bin")));
            Assert.IsTrue(files.Where(path => Path.GetFileName(path) == "same.bin").All(File.Exists));
            Assert.IsTrue(File.Exists(lease.File.Path));
        }
        body.Finish.SetResult();
        Assert.IsInstanceOfType<OkResult>(await writing);
        fixture.Uploads.CleanExpired(userId, token);
        Assert.IsFalse(File.Exists(lease.File.Path));
        Assert.IsInstanceOfType<OkResult>(await first.PutSyncProfile(busy with
        {
            DataName = "writing.bin",
            TransferDataHash = null
        }, token));
        await CheckDownload(fixture, userId, "writing", "writing.bin", token);
    }

    [TestMethod]
    public async Task PutSyncProfile_GroupWithMatchingArchiveHashStillRequiresSemanticValidation()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var archivePath = Path.Combine(fixture.RootDirectory, "ordinary.zip");
        await CreateArchiveAsync(archivePath, "unexpected.txt", "unexpected", token);
        var transferDataHash = await Utility.CalculateFileSHA256(archivePath, token);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = fixture.CreateController(new TestHubContext(), cache, token);
        await using var body = File.OpenRead(archivePath);
        controller.Request.Body = body;
        Assert.IsInstanceOfType<OkResult>(await controller.PutFileToFolder(Path.GetFileName(archivePath), token));
        var dto = new ProfileDto
        {
            Type = ProfileType.Group,
            Hash = new string('C', 64),
            Text = "group",
            HasData = true,
            DataName = Path.GetFileName(archivePath),
            TransferDataHash = transferDataHash,
            Size = 1,
        };

        var result = await controller.PutSyncProfile(dto, token);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(0, await fixture.DbContext.HistoryRecords.CountAsync(token));
    }

    [TestMethod]
    public async Task PutSyncProfile_ValidGroupPersistsAndPublishesServerVerifiedHash()
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var sourceFile = Path.Combine(fixture.RootDirectory, "ordinary-source.txt");
        await File.WriteAllTextAsync(sourceFile, "ordinary", token);
        var sourceProfile = new GroupProfile([sourceFile]);
        var clientArchivePath = (await sourceProfile.PrepareTransferData(
            Path.Combine(fixture.RootDirectory, "ordinary-client"), token))?.Path;
        Assert.IsNotNull(clientArchivePath);
        var dto = await sourceProfile.ToProfileDto(token);
        await using var body = File.OpenRead(clientArchivePath);
        var hubContext = new TestHubContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = fixture.CreateController(hubContext, cache, token);

        controller.Request.Body = body;
        Assert.IsInstanceOfType<OkResult>(await controller.PutFileToFolder(dto.DataName!, token));
        var result = await controller.PutSyncProfile(dto, token);

        Assert.IsInstanceOfType<OkResult>(result);
        var entity = await fixture.DbContext.HistoryRecords.SingleAsync(token);
        Assert.AreEqual(dto.TransferDataHash, entity.TransferDataHash);
        Assert.AreEqual(dto.TransferDataHash, hubContext.Client.LastProfile?.TransferDataHash);

        // A fresh copy of the same group skips ZIP creation when the server already has its history.
        var copiedAgain = await new GroupProfile([sourceFile]).ToProfileDto(token);
        hubContext.Client.LastProfile = null;
        Assert.IsInstanceOfType<OkResult>(await controller.PutSyncProfile(copiedAgain, token));
        Assert.AreEqual(dto.DataName, hubContext.Client.LastProfile?.DataName);
        Assert.AreEqual(dto.TransferDataHash, hubContext.Client.LastProfile?.TransferDataHash);
    }

    private static HistoryRecordDto CreateGroupDto(string profileHash)
    {
        return new HistoryRecordDto
        {
            Hash = profileHash,
            Type = ProfileType.Group,
            Text = "group",
            Size = 1,
            HasData = true,
        };
    }

    private static async Task CreateArchiveAsync(
        string archivePath, string entryName, string content, CancellationToken token)
    {
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry(entryName);
        await using var writer = new StreamWriter(entry.Open());
        await writer.WriteAsync(content.AsMemory(), token);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public async Task UpdateDeletedRecord_RespectsConflictAndRejectsMissingAttachment(bool attachment, bool localWins)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var stamp = DateTime.UtcNow;
        var entity = new HistoryRecordEntity
        {
            UserId = "user",
            Type = attachment ? ProfileType.File : ProfileType.Text,
            Text = "example",
            Hash = await Utility.CalculateSHA256("example", token),
            IsDeleted = true,
            TransferDataFile = attachment ? "removed.txt" : string.Empty,
            Version = 7,
            LastModified = stamp
        };
        fixture.DbContext.HistoryRecords.Add(entity);
        await fixture.DbContext.SaveChangesAsync(token);
        var (updated, server) = await fixture.Service.Update("user", entity.Type, entity.Hash,
            new HistoryRecordUpdateDto
            {
                IsDelete = false,
                Version = localWins ? 8 : 6,
                LastModified = stamp,
                Starred = true
            }, token);
        Assert.AreEqual<bool?>(localWins ? (attachment ? null : true) : false, updated);
        await fixture.DbContext.Entry(entity).ReloadAsync(token);
        Assert.AreEqual(!localWins || attachment, entity.IsDeleted);
        Assert.AreEqual(localWins && !attachment ? 8 : 7, entity.Version);
        if (!localWins)
        {
            Assert.IsNotNull(server);
            Assert.IsTrue(server.IsDeleted);
            Assert.AreEqual(7, server.Version);
        }
    }

    [TestMethod]
    [DataRow(false, "intact", true)]
    [DataRow(false, "missing", false)]
    [DataRow(true, "intact", true)]
    [DataRow(true, "missing", false)]
    [DataRow(true, "corrupt", false)]
    public async Task Patch_SameVersionRestoresOnlyCompleteLongText(bool pathsOnly, string attachment, bool canRestore)
    {
        var token = TestContext.CancellationTokenSource.Token;
        await using var fixture = await TestFixture.CreateAsync(token);
        var text = new string('x', 15000);
        var entity = await new TextProfile(text).ToHistoryEntity(
            fixture.ServerEnv.GetHistoryPersistentDir(), HistoryService.HARD_CODED_USER_ID, token);
        var path = Profile.GetFullPath(fixture.ServerEnv.GetHistoryPersistentDir(), entity.Type, entity.Hash, entity.FilePaths.Single());
        if (pathsOnly)
            entity.TransferDataFile = string.Empty;
        if (attachment == "missing")
            File.Delete(path);
        else if (attachment == "corrupt")
            await File.WriteAllTextAsync(path, "truncated", token);

        entity.IsDeleted = true;
        entity.Version = 11;
        fixture.DbContext.HistoryRecords.Add(entity);
        await fixture.DbContext.SaveChangesAsync(token);
        var controller = new HistoryController(fixture.Service)
        {
            ControllerContext = HistoryControllerContext.Create(token)
        };
        var result = await controller.Update(entity.Type, entity.Hash, new HistoryRecordUpdateDto
        {
            IsDelete = false,
            Starred = true,
            Version = 11,
            LastModified = entity.LastModified
        }, token);

        if (canRestore)
            Assert.IsInstanceOfType<OkObjectResult>(result);
        else
            Assert.IsInstanceOfType<NotFoundResult>(result);
        await fixture.DbContext.Entry(entity).ReloadAsync(token);
        Assert.AreEqual(!canRestore, entity.IsDeleted);
        Assert.AreEqual(canRestore, entity.Stared);
        Assert.AreEqual(11, entity.Version);
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        private TestFixture(
            string rootDirectory, ServerDbContext dbContext, ServerEnvProvider serverEnv,
            HistoryService service)
        {
            RootDirectory = rootDirectory;
            DbContext = dbContext;
            ServerEnv = serverEnv;
            Service = service;
            Uploads = new PendingUploadStore(serverEnv, Clock);
        }

        public string RootDirectory { get; }
        public ServerDbContext DbContext { get; }
        public ServerEnvProvider ServerEnv { get; }
        public HistoryService Service { get; }
        public UploadClock Clock { get; } = new();
        public PendingUploadStore Uploads { get; }

        public static async Task<TestFixture> CreateAsync(CancellationToken token)
        {
            var rootDirectory = Path.Combine(
                Path.GetTempPath(),
                $"SyncClipboard-HistoryTransferDataHashTests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var dbPath = Path.Combine(rootDirectory, "server.db");
            var options = new DbContextOptionsBuilder<ServerDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var serverEnv = new ServerEnvProvider(new TestWebHostEnvironment(rootDirectory));
            var dbContext = new ServerDbContext(options, serverEnv);
            await dbContext.Database.EnsureCreatedAsync(token);
            var service = new HistoryService(dbContext, serverEnv, null!);
            return new TestFixture(rootDirectory, dbContext, serverEnv, service);
        }

        public SyncClipboardController CreateController(
            TestHubContext hub, IMemoryCache cache, CancellationToken token, string userId = HistoryService.HARD_CODED_USER_ID)
        {
            return new SyncClipboardController(hub, new CurrentClipboardStore(ServerEnv, cache), Uploads, Service)
            {
                ControllerContext = HistoryControllerContext.Create(token, userId)
            };
        }

        public async Task<HistoryService> CreateCleanupServiceAsync(CancellationToken token)
        {
            const string user = HistoryService.HARD_CODED_USER_ID;
            DbContext.Users.Add(new UserEntity
            {
                UserId = user,
                UserName = "owner",
                PasswordHash = "unused",
                PasswordChangeRequired = false
            });
            DbContext.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = user });
            await DbContext.SaveChangesAsync(token);
            return new HistoryService(DbContext, ServerEnv, new TestHubContext());
        }

        public async ValueTask DisposeAsync()
        {
            await DbContext.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(RootDirectory, recursive: true);
        }
    }

    private sealed class TestWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = nameof(HistoryTransferDataHashTests);
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRootPath;
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestHubContext : IHubContext<SyncClipboardHub, ISyncClipboardClient>
    {
        public TestSyncClipboardClient Client { get; } = new();
        public IHubClients<ISyncClipboardClient> Clients => new TestHubClients(Client);
        public IGroupManager Groups { get; } = new TestGroupManager();
    }

    private sealed class TestHubClients(ISyncClipboardClient client) : IHubClients<ISyncClipboardClient>
    {
        public ISyncClipboardClient All => client;
        public ISyncClipboardClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => client;
        public ISyncClipboardClient Client(string connectionId) => client;
        public ISyncClipboardClient Clients(IReadOnlyList<string> connectionIds) => client;
        public ISyncClipboardClient Group(string groupName) => client;
        public ISyncClipboardClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => client;
        public ISyncClipboardClient Groups(IReadOnlyList<string> groupNames) => client;
        public ISyncClipboardClient User(string userId) => client;
        public ISyncClipboardClient Users(IReadOnlyList<string> userIds) => client;
    }

    private sealed class TestSyncClipboardClient : ISyncClipboardClient
    {
        public ProfileDto? LastProfile { get; set; }

        public Task RemoteProfileChanged(ProfileDto profile)
        {
            LastProfile = profile;
            return Task.CompletedTask;
        }

        public Task RemoteHistoryChanged(HistoryRecordDto historyRecordDto) => Task.CompletedTask;
        public Task EncryptionChanged() => Task.CompletedTask;
        public Task EncryptedProfileChanged(ProfileDto profile) => RemoteProfileChanged(profile);
        public Task EncryptedHistoryChanged(HistoryRecordDto historyRecordDto) => Task.CompletedTask;
    }

    private sealed class TestGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
