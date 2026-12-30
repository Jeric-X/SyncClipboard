using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using System.Threading.Channels;
using SyncClipboard.Core;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Models;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Shared.Utilities;
using System.Reflection;
using System.Runtime.CompilerServices;

using ServerHistoryService = SyncClipboard.Server.Core.Services.History.HistoryService;

namespace SyncClipboard.Test.Client.History;

[TestClass]
[DoNotParallelize]
public class HistoryUploadCoordinationTests
{
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;
    private static readonly string[] ExpectedEditedTags = ["工作"];
    private static readonly string[] ExpectedLocalTags = ["local"];
    private static readonly string[] ExpectedRemoteTags = ["Prompt", "工作"];
    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void SetObjectField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    [TestMethod]
    [DataRow(true, true, false, false, false)]
    [DataRow(true, false, false, false, false)]
    [DataRow(false, true, false, false, false)]
    [DataRow(false, false, false, false, false)]
    [DataRow(true, true, true, true, false)]
    [DataRow(true, true, true, false, false)]
    [DataRow(true, true, false, true, false)]
    [DataRow(true, true, false, false, true)]
    public async Task LivePush_BackfillsMissingMetadataByCapability(
        bool supportsTags, bool supportsTitle, bool clearedTags, bool clearedTitle, bool deleted)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "PUSH-BACKFILL",
            Text = "content",
            Title = "应用图标",
            Tags = [.. ExpectedLocalTags],
            Version = 3,
            SyncStatus = HistorySyncStatus.Synced
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Version++;
        f.RemoteRecord.Title = clearedTitle ? "" : null;
        f.RemoteRecord.Tags = clearedTags ? [] : null;
        f.RemoteRecord.IsDeleted = deleted;
        f.SetupMetadataUpdates(supportsTags, supportsTitle);
        _ = f.CreateSyncer();
        var saved = Signal();
        f.Manager.HistoryUpdated += updated =>
        {
            if (updated.SyncStatus == HistorySyncStatus.Synced)
                saved.TrySetResult(true);
        };
        var service = (SyncClipboard.Core.UserServices.ClipboardService.HistoryService)RuntimeHelpers.GetUninitializedObject(
            typeof(SyncClipboard.Core.UserServices.ClipboardService.HistoryService));
        SetObjectField(service, "historyManager", f.Manager);
        SetObjectField(service, "_historySyncServer", f.Server.Object);

        await service.ApplyRemoteHistoryChangeAsync(f.RemoteRecord, Token);
        if (!deleted)
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        var shouldBackfill = !deleted && ((supportsTags && !clearedTags) || (supportsTitle && !clearedTitle));
        Assert.AreEqual(shouldBackfill ? 1 : 0, f.Updates);
        var snapshot = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(snapshot);
        Assert.AreEqual(clearedTitle ? "" : "应用图标", snapshot.Title);
        CollectionAssert.AreEqual(clearedTags ? [] : ExpectedLocalTags, snapshot.Tags);
        Assert.AreEqual(deleted, snapshot.IsDeleted);
        AssertRemoteMetadata(f.RemoteRecord, shouldBackfill, supportsTags, supportsTitle, clearedTags, clearedTitle);
        Assert.AreEqual(0, f.Uploads);
    }

    private static void AssertRemoteMetadata(HistoryRecordDto remote, bool shouldBackfill,
        bool supportsTags, bool supportsTitle, bool clearedTags, bool clearedTitle)
    {
        Assert.AreEqual(clearedTitle ? "" : shouldBackfill && supportsTitle ? "应用图标" : null, remote.Title);
        if (clearedTags)
            Assert.IsEmpty(remote.Tags!);
        else if (shouldBackfill && supportsTags)
            CollectionAssert.AreEqual(ExpectedLocalTags, remote.Tags);
        else
            Assert.IsNull(remote.Tags);
    }

    [TestMethod]
    [DataRow("full", true)]
    [DataRow("incremental", true)]
    [DataRow("range", true)]
    [DataRow("full", false)]
    public async Task TitleBackfill_SynchronizesUnchangedRecordsOnlyWhenSupported(string mode, bool supportsTitle)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "NAME",
            Text = "content",
            Title = "应用图标",
            Version = 3,
            SyncStatus = HistorySyncStatus.Synced,
            LastModified = DateTime.UtcNow.AddDays(-1)
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Title = null;
        f.Server.Setup(x => x.SupportsHistoryTitleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(supportsTitle);
        f.SetupHistoryQuery();
        var syncer = f.CreateSyncer();

        if (mode == "range")
            await syncer.SyncRangeAsync(token: Token);
        else
            await syncer.SyncAllAsync(mode == "incremental" ? record.LastModified.AddMinutes(-1) : null, Token);

        Assert.AreEqual(supportsTitle ? record.Title : null, f.RemoteRecord.Title);
        Assert.IsTrue(supportsTitle ? f.Updates > 0 : f.Updates == 0);
        Assert.AreEqual(0, f.Uploads);
        var snapshot = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(snapshot);
        Assert.AreEqual(HistorySyncStatus.Synced, snapshot.SyncStatus);
        Assert.AreEqual("应用图标", snapshot.Title);
    }

    [TestMethod]
    public async Task TitleBackfill_ClearOnAnotherClientSurvivesLegacyStarUpdateAndReconnect()
    {
        await using var a = await Fixture.CreateAsync(Token);
        await using var b = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "TWO-CLIENTS",
            Text = "content",
            Version = 3,
            SyncStatus = HistorySyncStatus.Synced
        };
        a.Db.Add(record);
        await a.Db.SaveChangesAsync(Token);
        a.RemoteRecord = record.ToHistoryRecordDto();
        await a.Manager.SetTitleAsync(HistoryRecordKey.From(record), "应用图标", Token);
        await using var serverDb = new ServerDbContext();
        serverDb.Database.SetConnectionString("Data Source=:memory:");
        await serverDb.Database.OpenConnectionAsync(Token);
        await serverDb.Database.EnsureCreatedAsync(Token);
        serverDb.Add(a.RemoteRecord.ToEntity(ServerHistoryService.HARD_CODED_USER_ID));
        await serverDb.SaveChangesAsync(Token);
        var server = new ServerHistoryService(serverDb, a, null!);
        a.Server.Setup(x => x.SupportsHistoryTitleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        a.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .Returns<ProfileType, string, HistoryRecordUpdateDto, CancellationToken>(async (type, hash, dto, ct) =>
            {
                Interlocked.Increment(ref a.Updates);
                var (updated, saved) = await server.Update(ServerHistoryService.HARD_CODED_USER_ID, type, hash, dto, ct);
                a.RemoteRecord = saved!;
                if (updated is false)
                    throw new RemoteHistoryConflictException("server metadata retained", saved!.ToUpdateDto());
                return saved!.ToUpdateDto();
            });
        a.SetupHistoryQuery();
        var syncer = a.CreateSyncer();
        await syncer.SyncAllAsync(null, Token);
        Assert.AreEqual("应用图标", a.RemoteRecord.Title);
        await b.Manager.SyncRemoteHistoryAsync([a.RemoteRecord], Token);
        var second = await b.Db.HistoryRecords.SingleAsync(Token);
        Assert.AreEqual("应用图标", second.Title);
        await b.Manager.SetTitleAsync(HistoryRecordKey.From(second), "", Token);
        await b.Db.Entry(second).ReloadAsync(Token);
        var (_, cleared) = await server.Update(ServerHistoryService.HARD_CODED_USER_ID, second.Type, second.Hash,
            new HistoryRecordUpdateDto { Title = second.Title, Version = second.Version, LastModified = second.LastModified }, Token);
        Assert.AreEqual("", cleared!.Title);
        var (_, starred) = await server.Update(ServerHistoryService.HARD_CODED_USER_ID, second.Type, second.Hash,
            new HistoryRecordUpdateDto { Starred = true, Version = cleared.Version + 1, LastModified = DateTimeOffset.Now }, Token);
        a.RemoteRecord = starred!;
        await syncer.SyncAllAsync(null, Token);
        await b.Manager.SyncRemoteHistoryAsync([starred!], Token);
        await a.Db.Entry(record).ReloadAsync(Token);
        await b.Db.Entry(second).ReloadAsync(Token);
        Assert.AreEqual("", record.Title);
        Assert.AreEqual("", second.Title);
        Assert.IsTrue(record.Stared);
        Assert.IsTrue(second.Stared);
        var updates = a.Updates;
        await syncer.SyncAllAsync(null, Token);
        Assert.AreEqual(updates, a.Updates);
        await a.Db.Entry(record).ReloadAsync(Token);
        await b.Db.Entry(second).ReloadAsync(Token);
        Assert.AreEqual(HistorySyncStatus.Synced, record.SyncStatus);
        Assert.AreEqual(HistorySyncStatus.Synced, second.SyncStatus);
        Assert.AreEqual(0, a.Uploads);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("远端标题")]
    public async Task TitleBackfill_PreservesKnownServerTitle(string title)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "KNOWN",
            Text = "content",
            Title = "旧标题",
            Version = 3,
            SyncStatus = HistorySyncStatus.Synced
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Title = title;
        f.Server.Setup(x => x.SupportsHistoryTitleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        f.SetupHistoryQuery();

        await f.CreateSyncer().SyncAllAsync(null, Token);

        await f.Db.Entry(record).ReloadAsync(Token);
        Assert.AreEqual(title, record.Title);
        Assert.AreEqual(title, f.RemoteRecord.Title);
        Assert.AreEqual(0, f.Updates);
        Assert.AreEqual(0, f.Uploads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StarUpdate_PreservesRemoteTagsUnlessLocalTagsAreKnownEmpty(bool knownEmpty)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Hash = "STARRED",
            Type = ProfileType.Text,
            Stared = true,
            Version = 2,
            Tags = knownEmpty ? [] : null,
            SyncStatus = HistorySyncStatus.NeedSync
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Starred = false;
        f.RemoteRecord.Tags = [.. ExpectedRemoteTags];

        // A delayed notification predates both the remote tags and the pending local star.
        var delayed = record.ToHistoryRecordDto();
        delayed.Version--;
        delayed.Starred = false;
        delayed.Tags = ["outdated"];
        await f.Manager.SyncRemoteHistoryAsync([delayed], Token);

        await f.CreateSyncer().SyncOneAsync(record, Token);

        Assert.IsTrue(f.RemoteRecord.Starred);
        var expected = knownEmpty ? [] : ExpectedRemoteTags;
        CollectionAssert.AreEqual(expected, f.RemoteRecord.Tags);
        var saved = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(saved);
        CollectionAssert.AreEqual(expected, saved.Tags);
    }

    [TestMethod]
    [DataRow("full", true)]
    [DataRow("incremental", true)]
    [DataRow("range", true)]
    [DataRow("full", false)]
    [DataRow("incremental", false)]
    [DataRow("range", false)]
    public async Task SyncFetchedRecords_BackfillsMissingTagsWhenSupported(string syncMode, bool supportsTags)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "UPGRADE",
            Text = "content",
            Tags = ["local"],
            Version = 3,
            SyncStatus = HistorySyncStatus.Synced,
            LastModified = DateTime.UtcNow.AddDays(-1)
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Tags = null;
        await using var serverDb = new ServerDbContext();
        serverDb.Database.SetConnectionString("Data Source=:memory:");
        await serverDb.Database.OpenConnectionAsync(Token);
        await serverDb.Database.EnsureCreatedAsync(Token);
        serverDb.Add(f.RemoteRecord.ToEntity(ServerHistoryService.HARD_CODED_USER_ID));
        await serverDb.SaveChangesAsync(Token);
        var serverService = new ServerHistoryService(serverDb, f, null!);
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .Returns<ProfileType, string, HistoryRecordUpdateDto, CancellationToken>(async (type, hash, dto, ct) =>
            {
                Interlocked.Increment(ref f.Updates);
                var (updated, saved) = await serverService.Update(ServerHistoryService.HARD_CODED_USER_ID, type, hash, dto, ct);
                f.RemoteRecord = saved!;
                if (updated is false)
                    throw new RemoteHistoryConflictException("server metadata retained", saved!.ToUpdateDto());
                return saved!.ToUpdateDto();
            });
        f.Server.Setup(x => x.SupportsHistoryTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(supportsTags);
        f.SetupHistoryQuery();
        var syncer = f.CreateSyncer();

        if (syncMode == "range")
            await syncer.SyncRangeAsync(token: Token);
        else
            await syncer.SyncAllAsync(syncMode == "incremental" ? record.LastModified.AddMinutes(-1) : null, Token);

        if (supportsTags)
            CollectionAssert.AreEqual(ExpectedLocalTags, f.RemoteRecord.Tags);
        else
        {
            Assert.AreEqual(0, f.Updates);
            Assert.IsNull(f.RemoteRecord.Tags);
        }
        var saved = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(saved);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
        CollectionAssert.AreEqual(ExpectedLocalTags, saved.Tags);
        Assert.AreEqual(f.RemoteRecord.LastModified.UtcDateTime, saved.LastModified);
    }

    [TestMethod]
    [DataRow("[]", false)]
    [DataRow("[\"remote\"]", false)]
    [DataRow(null, true)]
    public async Task TagBackfill_PreservesExplicitRemoteTagsAndDeletion(string? remoteTags, bool deleted)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "EXPLICIT",
            Text = "content",
            Tags = ["local"],
            Version = 3,
            SyncStatus = HistorySyncStatus.Synced
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Version++;
        f.RemoteRecord.IsDeleted = deleted;
        f.RemoteRecord.Tags = remoteTags is null ? null : System.Text.Json.JsonSerializer.Deserialize<string[]>(remoteTags);
        f.Server.Setup(x => x.SupportsHistoryTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        f.SetupHistoryQuery();

        await f.CreateSyncer().SyncAllAsync(null, Token);

        Assert.AreEqual(0, f.Updates);
        Assert.AreEqual(deleted, f.RemoteRecord.IsDeleted);
        if (!deleted)
        {
            var saved = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
            Assert.IsNotNull(saved);
            CollectionAssert.AreEqual(f.RemoteRecord.Tags, saved.Tags);
        }
    }

    [TestMethod]
    public async Task TagBackfill_FailedUploadRetriesAndKeepsNewerServerMetadata()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "RETRY",
            Text = "content",
            Tags = ["local"],
            Version = 3,
            SyncStatus = HistorySyncStatus.Synced,
            LastModified = DateTime.UtcNow.AddDays(-1)
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Version = 10;
        f.RemoteRecord.Starred = true;
        f.RemoteRecord.Tags = null;
        f.Server.Setup(x => x.SupportsHistoryTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        f.SetupHistoryQuery();
        var uploadFails = true;
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .Returns<ProfileType, string, HistoryRecordUpdateDto, CancellationToken>((_, _, dto, _) =>
            {
                if (uploadFails)
                    throw new HttpRequestException("offline");
                f.RemoteRecord.Tags = dto.Tags;
                f.RemoteRecord.Version = dto.Version!.Value;
                f.RemoteRecord.LastModified = dto.LastModified!.Value;
                f.RemoteRecord.Starred = dto.Starred!.Value;
                return Task.FromResult<HistoryRecordUpdateDto?>(f.RemoteRecord.ToUpdateDto());
            });
        var syncer = f.CreateSyncer();
        var modifiedAfter = record.LastModified.AddMinutes(-1);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => syncer.SyncAllAsync(modifiedAfter, Token));
        var pending = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(pending);
        Assert.AreEqual(HistorySyncStatus.NeedSync, pending.SyncStatus);
        Assert.IsTrue(pending.Stared);
        CollectionAssert.AreEqual(ExpectedLocalTags, pending.Tags);
        uploadFails = false;
        await syncer.SyncAllAsync(modifiedAfter, Token);
        CollectionAssert.AreEqual(ExpectedLocalTags, f.RemoteRecord.Tags);
        Assert.IsTrue(f.RemoteRecord.Starred);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TagBackfill_AppliesFinalServerMetadata(bool conflict)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "BACKFILL",
            Text = "content",
            Tags = ["local"],
            Version = 3,
            SyncStatus = HistorySyncStatus.NeedSync,
            LastModified = DateTime.UtcNow.AddDays(-1)
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        var savedTime = DateTimeOffset.UtcNow;
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .Returns<ProfileType, string, HistoryRecordUpdateDto, CancellationToken>((_, _, dto, _) =>
            {
                var result = new HistoryRecordUpdateDto
                {
                    Tags = dto.Tags,
                    Version = 10,
                    Starred = true,
                    LastModified = savedTime
                };
                if (conflict)
                    throw new RemoteHistoryConflictException("server metadata retained", result);
                return Task.FromResult<HistoryRecordUpdateDto?>(result);
            });

        await f.CreateSyncer().SyncOneAsync(record, Token);

        var saved = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(saved);
        CollectionAssert.AreEqual(ExpectedLocalTags, saved.Tags);
        Assert.IsTrue(saved.Stared);
        Assert.AreEqual(10, saved.Version);
        Assert.AreEqual(savedTime.UtcDateTime, saved.LastModified);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("[]")]
    [DataRow("[\" 工作 \",\"Prompt\",\"Prompt\"]")]
    public async Task ContentUpload409_AppliesRemoteTagsBeforeMarkingSynced(string? tagsJson)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("upload tag conflict");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Tags = ["local"];
        record.Title = "local";
        record.Version = 2;
        await f.Db.SaveChangesAsync(Token);
        var tags = tagsJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<string[]>(tagsJson);
        f.Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RemoteHistoryConflictException("conflict", new HistoryRecordUpdateDto
            {
                Tags = tags,
                Title = tags is null ? null : tags.Length == 0 ? "" : "server",
                Version = 3,
                Starred = true,
                LastModified = new DateTimeOffset(record.LastModified.AddSeconds(1))
            }));

        await f.Queue.Upload(profile, ct: Token);

        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        var expectedTags = tagsJson is null ? ExpectedLocalTags : tagsJson == "[]" ? [] : ExpectedRemoteTags;
        CollectionAssert.AreEqual(expectedTags, saved.Tags);
        Assert.AreEqual(tagsJson is null ? "local" : tagsJson == "[]" ? "" : "server", saved.Title);
        Assert.AreEqual(3, saved.Version);
        Assert.IsTrue(saved.Stared);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("应用图标")]
    public async Task ContentUpload_TransmitsTheStoredTitle(string? title)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("titled upload");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Title = title;
        await f.Db.SaveChangesAsync(Token);

        await f.Queue.Upload(profile, ct: Token);

        Assert.IsNotNull(f.RemoteRecord);
        Assert.AreEqual(title, f.RemoteRecord.Title);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(title, saved.Title);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow("新标题", false)]
    [DataRow("", true)]
    [DataRow("新标题", true)]
    public async Task TitleEdit_SynchronizesTheFinalTitleThroughPatch(string title, bool syncEnabledDuringEdit)
    {
        await using var f = await Fixture.CreateAsync(Token);
        f.RuntimeConfig.EnableSyncHistory = syncEnabledDuringEdit;
        var record = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "NAME",
            Title = "original",
            SyncStatus = HistorySyncStatus.Synced
        };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        await f.Manager.SetTitleAsync(HistoryRecordKey.From(record), title, Token);

        await f.Db.Entry(record).ReloadAsync(Token);
        Assert.AreEqual(HistorySyncStatus.NeedSync, record.SyncStatus);
        f.RuntimeConfig.EnableSyncHistory = true;
        await f.CreateSyncer().SyncNeedUpdateAsync(Token);

        Assert.AreEqual(title, f.RemoteRecord.Title);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(title, saved.Title);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
        Assert.AreEqual(0, f.Uploads);
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("", false)]
    [DataRow("  server  ", false)]
    [DataRow(null, true)]
    [DataRow("", true)]
    [DataRow("  server  ", true)]
    public async Task PatchResponse_MergesTitleUsingTheExistingMetadataRules(string? title, bool conflict)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord { Type = ProfileType.Text, Hash = "NAME", Title = "local", SyncStatus = HistorySyncStatus.NeedSync };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        var response = new HistoryRecordUpdateDto { Title = title, Version = 7, Starred = true };
        f.Server.Setup(x => x.UpdateHistoryAsync(record.Type, record.Hash,
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .Returns(() => conflict ? Task.FromException<HistoryRecordUpdateDto?>(
                new RemoteHistoryConflictException("conflict", response)) : Task.FromResult<HistoryRecordUpdateDto?>(response));

        await f.CreateSyncer().SyncOneAsync(record, Token);

        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(title?.Trim() ?? "local", saved.Title);
        Assert.AreEqual(7, saved.Version);
        Assert.IsTrue(saved.Stared);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
    }

    [TestMethod]
    public async Task LateAcknowledgement_PreservesANewerTitleEdit()
    {
        await using var f = await Fixture.CreateAsync(Token);
        f.RuntimeConfig.EnableSyncHistory = true;
        var record = new HistoryRecord { Type = ProfileType.Text, Hash = "NAME", Title = "first", SyncStatus = HistorySyncStatus.NeedSync };
        f.Db.Add(record);
        await f.Db.SaveChangesAsync(Token);
        var sent = await f.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(sent);
        await f.Manager.SetTitleAsync(HistoryRecordKey.From(record), "second", Token);
        sent.SyncStatus = HistorySyncStatus.Synced;

        Assert.IsFalse(await f.Manager.TryApplySyncResponseAsync(sent, sent.Version, sent.LastModified, Token));

        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual("second", saved.Title);
        Assert.AreEqual(HistorySyncStatus.NeedSync, saved.SyncStatus);
    }

    [TestMethod]
    public async Task LateSyncAcknowledgement_PreservesNewerLocalTagsAndPendingState()
    {
        await using var fixture = await Fixture.CreateAsync(Token);
        var record = new HistoryRecord { Type = ProfileType.Text, Hash = "pending", SyncStatus = HistorySyncStatus.NeedSync };
        fixture.Db.Add(record);
        await fixture.Db.SaveChangesAsync(Token);
        var sent = await fixture.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(sent);
        await fixture.Manager.EditTagsAsync([HistoryRecordKey.From(record)], ["工作"], [], Token);
        sent.SyncStatus = HistorySyncStatus.Synced;
        await fixture.Manager.TryApplySyncResponseAsync(sent, sent.Version, sent.LastModified, Token);
        var saved = await fixture.Manager.GetSyncSnapshotAsync(HistoryRecordKey.From(record), Token);
        Assert.IsNotNull(saved);
        CollectionAssert.AreEqual(ExpectedEditedTags, saved.Tags);
        Assert.AreEqual(HistorySyncStatus.NeedSync, saved.SyncStatus);
    }

    [TestMethod]
    public async Task EncryptionSetup_LocalCopyRemainsPendingUntilFirstUnlockedSync()
    {
        await using var f = await Fixture.CreateAsync(Token);
        using var encryption = new EncryptionManager(f.UserConfig);
        var server = new ServerEncryption(new HistoryEncryptionTarget(), encryption);
        server.Activate(null);
        await server.RefreshAsync();
        SetObjectField(f.Factory, "_encryption", encryption);
        var syncer = f.CreateSyncer();
        f.SetupHistoryQuery();

        await f.Manager.AddLocalProfile(new TextProfile("copied before setup"), token: Token);
        await f.Queue.WaitAllTasks(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(0, f.Uploads);
        Assert.AreEqual(HistorySyncStatus.LocalOnly, (await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token)).SyncStatus);

        await server.UnlockAsync("test-only password", remember: false);
        await syncer.SyncAllAsync(null, Token);
        Assert.AreEqual(1, f.Uploads);
        Assert.AreEqual(HistorySyncStatus.Synced, (await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token)).SyncStatus);
    }

    [TestMethod]
    public async Task EncryptionBlocked_ManualTransfersReportTheReasonWithoutStoppingTheQueue()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("manual transfer");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var blocked = new EncryptionSyncException(EncryptionStatus.Locked, storage: false);
        f.Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RemoteServerException("History unavailable", blocked));

        // Five ordinary failures would stop the queue.
        for (var attempt = 0; attempt < 5; ++attempt)
        {
            var task = await f.Queue.EnqueueUpload(profile, ct: Token);
            Assert.AreEqual(TransferTaskStatus.Failed, await task.CompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.AreEqual(blocked.Message, task.ErrorMessage);
        }
        var error = await Assert.ThrowsExactlyAsync<EncryptionSyncException>(
            () => f.Queue.Upload(profile, ct: Token).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.AreEqual(blocked.Message, error.Message);
        f.Server.Verify(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(6));
        Assert.AreEqual(HistorySyncStatus.LocalOnly, (await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token)).SyncStatus);

        f.Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HistoryRecordDto?)null);
        var resumed = await f.Queue.EnqueueUpload(profile, ct: Token);
        Assert.AreEqual(TransferTaskStatus.Completed, await resumed.CompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.AreEqual(1, f.Uploads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ImmediateUploadAndQueuedUpload_ShareOneTransfer(bool queueFirst)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("shared transfer");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var entered = Signal();
        var release = Signal();
        f.Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns<HistoryRecordDto, FileHashInfo?, IProgress<HttpDownloadProgress>?, CancellationToken>(async (dto, _, _, ct) =>
            {
                Interlocked.Increment(ref f.Uploads);
                entered.TrySetResult(true);
                await release.Task.WaitAsync(ct);
                f.RemoteRecord = dto;
                return dto;
            });
        Task immediate;
        TransferTask queued;
        if (queueFirst)
        {
            // A stopped background queue must still allow clipboard callers to promote the pending task.
            SetObjectField(f.Queue, "_isQueueStopped", true);
            queued = await f.Queue.EnqueueUpload(profile, ct: Token);
            immediate = f.Queue.Upload(profile, ct: Token);
        }
        else
        {
            immediate = f.Queue.Upload(profile, ct: Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            queued = await f.Queue.EnqueueUpload(profile, ct: Token);
        }
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var duplicate = f.Queue.Upload(new TextProfile("shared transfer"), ct: Token);
        release.SetResult(true);
        await Task.WhenAll(immediate, duplicate).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(TransferTaskStatus.Completed, await queued.CompletionSource.Task.WaitAsync(Token));
        Assert.AreEqual(1, f.Uploads);
        Assert.AreEqual(0, f.Updates);
    }

    [TestMethod]
    public async Task ConcurrentRegistrations_ExecuteOneUpload()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("concurrent registration");
        _ = f.CreateSyncer();
        await profile.GetHash(Token);
        await f.Queue.ActiveTaskAddMutex.WaitAsync(Token);
        var queued = f.Queue.EnqueueUpload(profile, ct: Token);
        var first = f.Queue.Upload(profile, ct: Token);
        var second = f.Queue.Upload(profile, ct: Token);
        f.Queue.ActiveTaskAddMutex.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(TransferTaskStatus.Completed, await (await queued).CompletionSource.Task.WaitAsync(Token));
        Assert.AreEqual(1, f.Uploads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExistingRemote_SynchronizesOnlyNewerProperties(bool remoteNewer)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var source = Path.Combine(f.GetPersistentDir(), "existing.txt");
        await File.WriteAllTextAsync(source, "existing metadata", Token);
        var profile = new FileProfile(source);
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Version = 10;
        record.Stared = true;
        record.LastAccessed = DateTime.UtcNow;
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Version = remoteNewer ? 11 : 9;
        f.RemoteRecord.Starred = false;
        f.RemoteRecord.LastAccessed = record.LastAccessed.AddMinutes(-1);
        record.FilePath = [];
        record.TransferDataFile = null;
        record.TransferDataHash = null;
        record.IsLocalFileReady = false;
        await f.Db.SaveChangesAsync(Token);
        var patchEntered = Signal();
        var releasePatch = Signal();
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .Returns<ProfileType, string, HistoryRecordUpdateDto, CancellationToken>(async (_, _, dto, ct) =>
            {
                Interlocked.Increment(ref f.Updates);
                patchEntered.TrySetResult(true);
                await releasePatch.Task.WaitAsync(ct);
                f.RemoteRecord.Version = dto.Version!.Value;
                f.RemoteRecord.Starred = dto.Starred!.Value;
                return (HistoryRecordUpdateDto?)null;
            });
        _ = f.CreateSyncer();
        var synced = Signal();
        f.Manager.HistoryUpdated += updated =>
        {
            if (updated.SyncStatus == HistorySyncStatus.Synced)
                synced.TrySetResult(true);
        };
        try
        {
            await f.Queue.Upload(profile, ct: Token);
            if (!remoteNewer)
                await patchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.AreEqual(remoteNewer ? 0 : 1, f.Updates);
        }
        finally
        {
            releasePatch.TrySetResult(true);
        }
        await synced.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await f.Queue.Upload(profile, ct: Token);
        Assert.AreEqual(0, f.Uploads);
        Assert.AreEqual(remoteNewer ? 0 : 1, f.Updates);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(!remoteNewer, saved.Stared);
        Assert.AreEqual(remoteNewer ? 11 : 10, saved.Version);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
        Assert.IsTrue(saved.IsLocalFileReady);
        Assert.IsTrue(await saved.ToProfile().IsDataComplete(false, Token));
    }

    [TestMethod]
    public async Task EditDuringUpload_UsesServerPropertiesWhenVersionsTie()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("edit in flight");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var expectedVersion = (await f.Manager.GetOrCreateHistoryRecord(profile, Token)).Version + 1;
        var entered = Signal();
        var release = Signal();
        f.Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns<HistoryRecordDto, FileHashInfo?, IProgress<HttpDownloadProgress>?, CancellationToken>(async (dto, _, _, ct) =>
            {
                f.Uploads++;
                entered.SetResult(true);
                await release.Task.WaitAsync(ct);
                dto.Version = expectedVersion;
                f.RemoteRecord = dto;
                return dto;
            });
        var upload = f.Queue.Upload(profile, ct: Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var edit = await f.Manager.GetOrCreateHistoryRecord(profile, Token);
        edit.Stared = true;
        await f.Manager.UpdateHistoryProperty(edit, Token);
        _ = f.CreateSyncer();
        var synced = Signal();
        f.Manager.HistoryUpdated += updated =>
        {
            if (updated.SyncStatus == HistorySyncStatus.Synced)
                synced.TrySetResult(true);
        };
        release.SetResult(true);
        await upload.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await synced.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.IsFalse(saved.Stared);
        Assert.IsFalse(f.RemoteRecord!.Starred);
        Assert.AreEqual(expectedVersion, saved.Version);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
        Assert.AreEqual(1, f.Uploads);
        Assert.AreEqual(0, f.Updates);
    }

    [TestMethod]
    public async Task PropertyUpdate404_FallsBackToContentUpload()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("missing after get");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Version = 2;
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Version = 1;
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                f.RemoteRecord = null;
                throw new RemoteHistoryNotFoundException("missing");
            });
        await f.CreateSyncer().SyncOneAsync(record, Token);
        await f.Queue.WaitAllTasks(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(1, f.Uploads);
        Assert.AreEqual(2, f.RemoteRecord!.Version);
    }

    [TestMethod]
    public async Task PropertyUpdate409_AcceptsRemoteWithoutUploadingContent()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("conflict after get");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Version = 2;
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Version = 1;
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RemoteHistoryConflictException("conflict", new HistoryRecordUpdateDto
            {
                Version = 3,
                Starred = true,
                IsDelete = false,
                LastModified = record.LastModified
            }));
        await f.CreateSyncer().SyncOneAsync(record, Token);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(3, saved.Version);
        Assert.IsTrue(saved.Stared);
        Assert.AreEqual(0, f.Uploads);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task TagEdit_SynchronizesReplacementOrClearBeforeMarkingSynced(bool clear, bool unknownLocalTags)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("tag editing");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Tags = unknownLocalTags ? null : ["old"];
        record.SyncStatus = HistorySyncStatus.Synced;
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Tags = ["old"];
        _ = f.CreateSyncer();
        var synced = Signal();
        f.Manager.HistoryUpdated += updated =>
        {
            if (updated.SyncStatus == HistorySyncStatus.Synced
                && f.Db.HistoryRecords.AsNoTracking().Single(r => r.ID == updated.ID).SyncStatus == HistorySyncStatus.Synced)
                synced.TrySetResult(true);
        };

        await f.Manager.EditTagsAsync([HistoryRecordKey.From(record)], clear ? [] : ["new"], clear || !unknownLocalTags ? ["old"] : [], Token);
        await synced.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        string[] expected = clear ? [] : ["new"];
        CollectionAssert.AreEqual(expected, f.RemoteRecord.Tags);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        CollectionAssert.AreEqual(expected, saved.Tags);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
        Assert.AreEqual(1, f.Updates);
        Assert.AreEqual(0, f.Uploads);
    }

    [TestMethod]
    public async Task AddedRecord_WithClipboardSyncAndPullEnabled_StillUploads()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var previous = AppCore.TryGetCurrent();
        var constructor = typeof(ConfigManager).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType != typeof(string));
        var config = (ConfigManager)constructor.Invoke([null, null]);
        typeof(ConfigBase).GetProperty(nameof(ConfigBase.Path))!.SetValue(config, Path.Combine(f.GetPersistentDir(), "config.json"));
        config.SetConfig(new SyncConfig { SyncSwitchOn = true, PullSwitchOn = true, EnableUploadText = true });
        using var services = new ServiceCollection().AddSingleton<IProfileEnv>(f).AddSingleton(config).BuildServiceProvider();
        var app = (AppCore)RuntimeHelpers.GetUninitializedObject(typeof(AppCore));
        SetObjectField(app, "<Services>k__BackingField", services);
        SetObjectField(app, "<ConfigManager>k__BackingField", config);
        typeof(AppCore).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, app);
        try
        {
            var runtime = new ConfigBase(Path.Combine(f.GetPersistentDir(), "runtime.json"));
            runtime.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = true });
            using var session = new HistorySyncSession(f.Factory, runtime);
            _ = new HistorySyncer(f.Manager, f.Factory, Mock.Of<ILogger>(), f.Queue, runtime, session);
            var completed = Signal();
            f.Queue.TaskStatusChanged += (_, task) =>
            {
                if (task.Status == TransferTaskStatus.Completed)
                    completed.TrySetResult(true);
            };
            await f.Manager.AddLocalProfile(new TextProfile("new history while pulling"), token: Token);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.AreEqual(1, f.Uploads);
            Assert.AreEqual(HistorySyncStatus.Synced, (await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token)).SyncStatus);
        }
        finally
        {
            typeof(AppCore).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, previous);
        }
    }

    [TestMethod]
    public async Task ClearedTask_LateResponseCannotOverwriteOrRemoveReplacement()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("replacement transfer");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var entered = Signal();
        var release = Signal();
        f.Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns<HistoryRecordDto, FileHashInfo?, IProgress<HttpDownloadProgress>?, CancellationToken>(async (dto, _, _, _) =>
            {
                entered.SetResult(true);
                await release.Task;
                dto.Version = 100;
                return dto;
            });
        var registration = typeof(HistoryTransferQueue).GetMethod("GetOrAddTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var oldTask = await (Task<TransferTask>)registration.Invoke(f.Queue,
            [TransferType.Upload, profile, true, null, Token])!;
        var execute = typeof(HistoryTransferQueue).GetMethod("ExecuteTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var oldExecution = (Task<TransferTaskStatus>)execute.Invoke(f.Queue, [oldTask])!;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        f.Queue.ClearQueue();
        Assert.AreEqual(TransferTaskStatus.Cancelled, await oldTask.CompletionSource.Task.WaitAsync(Token));
        var replacementEntered = Signal();
        var replacementRelease = Signal();
        f.Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns<HistoryRecordDto, FileHashInfo?, IProgress<HttpDownloadProgress>?, CancellationToken>(async (dto, _, _, ct) =>
            {
                replacementEntered.SetResult(true);
                await replacementRelease.Task.WaitAsync(ct);
                dto.Version = 3;
                f.RemoteRecord = dto;
                return dto;
            });
        var replacement = f.Queue.Upload(profile, ct: Token);
        await replacementEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        release.SetResult(true);
        Assert.AreEqual(TransferTaskStatus.Cancelled, await oldExecution.WaitAsync(TimeSpan.FromSeconds(5), Token));
        var task = f.Queue.GetTaskByProfileId(await profile.GetProfileId(Token));
        Assert.IsNotNull(task);
        Assert.AreNotSame(oldTask, task);
        Assert.IsFalse(replacement.IsCompleted);
        replacementRelease.SetResult(true);
        await replacement.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(3, (await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token)).Version);
    }

    [TestMethod]
    public async Task PromotedUpload_ContinuesWhenPendingQueueFails()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("promoted pending transfer");
        await f.Manager.AddLocalProfile(profile, token: Token);
        SetObjectField(f.Queue, "_isQueueStopped", true);
        var queued = await f.Queue.EnqueueUpload(profile, ct: Token);
        var entered = Signal();
        var release = Signal();
        f.Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns<HistoryRecordDto, FileHashInfo?, IProgress<HttpDownloadProgress>?, CancellationToken>(async (dto, _, _, ct) =>
            {
                entered.SetResult(true);
                await release.Task.WaitAsync(ct);
                f.RemoteRecord = dto;
                return dto;
            });
        var immediate = f.Queue.Upload(profile, ct: Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        InvokeQueue(f.Queue, "MarkAllQueuedTasksAsFailed");
        var completedBeforeResponse = queued.CompletionSource.Task.IsCompleted;
        release.SetResult(true);
        await immediate.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.IsFalse(completedBeforeResponse);
        Assert.AreEqual(TransferTaskStatus.Completed, queued.Status);
    }

    [TestMethod]
    public async Task CompletedUpload_DisposesItsCancellationSource()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("dispose completed transfer");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var task = await f.Queue.EnqueueUpload(profile, ct: Token);
        await task.CompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await WaitForDisposedAsync(task.CancellationSource);
    }

    [TestMethod]
    public async Task ClearQueue_CancelsRunningRequestAndReleasesResources()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("dispose cancelled transfer");
        await f.Manager.AddLocalProfile(profile, token: Token);
        SetObjectField(f.Queue, "_isQueueStopped", true);
        var entered = Signal();
        var release = Signal();
        var notifications = Channel.CreateUnbounded<TransferTask>();
        f.Queue.TaskStatusChanged += (_, changed) => notifications.Writer.TryWrite(changed);
        CancellationToken requestToken = default;
        TransferTask? replacement = null;
        f.Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns<HistoryRecordDto, FileHashInfo?, IProgress<HttpDownloadProgress>?, CancellationToken>(async (_, _, _, ct) =>
            {
                requestToken = ct;
                using var registration = ct.Register(() =>
                {
                    // Cancellation callbacks may synchronously wait for a new registration on another thread.
                    replacement = Task.Run(() => f.Queue.EnqueueUpload(profile, ct: Token), Token)
                        .WaitAsync(TimeSpan.FromSeconds(5), Token).GetAwaiter().GetResult();
                });
                entered.SetResult(true);
                await release.Task;
                throw new IOException("request failed after cancellation");
            });
        var register = typeof(HistoryTransferQueue).GetMethod("GetOrAddTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = await (Task<TransferTask>)register.Invoke(f.Queue,
            [TransferType.Upload, profile, true, null, Token])!;
        var pending = await f.Queue.EnqueueUpload(new TextProfile("another cancelled transfer"), ct: Token);
        var pendingToken = pending.CancellationSource.Token;
        var cancellationCallbacks = 0;
        void CancelCallback()
        {
            if (Interlocked.Increment(ref cancellationCallbacks) == 1)
                throw new InvalidOperationException("first cancellation callback failed");
        }
        using var runningRegistration = task.CancellationSource.Token.Register(CancelCallback);
        using var pendingRegistration = pendingToken.Register(CancelCallback);
        var execute = typeof(HistoryTransferQueue).GetMethod("ExecuteTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var execution = (Task<TransferTaskStatus>)execute.Invoke(f.Queue, [task])!;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        try
        {
            f.Queue.ClearQueue();
            Assert.IsTrue(requestToken.IsCancellationRequested);
            Assert.AreEqual(TransferTaskStatus.Cancelled, await task.CompletionSource.Task.WaitAsync(Token));
            Assert.IsTrue(pendingToken.IsCancellationRequested);
            Assert.AreEqual(TransferTaskStatus.Cancelled,
                await pending.CompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.AreEqual(2, cancellationCallbacks);
            await WaitForDisposedAsync(task.CancellationSource);
            await WaitForDisposedAsync(pending.CancellationSource);
        }
        finally
        {
            release.TrySetResult(true);
        }
        Assert.AreEqual(TransferTaskStatus.Cancelled, await execution.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.IsNotNull(replacement);
        Assert.AreSame(replacement, f.Queue.GetTaskByProfileId(await profile.GetProfileId(Token)));
        Assert.IsFalse(replacement.CompletionSource.Task.IsCompleted);
        notifications.Writer.Complete();
        await AssertReplacementRemainsVisibleAsync(f, profile, notifications);
    }

    private async Task AssertReplacementRemainsVisibleAsync(
        Fixture fixture, Profile profile, Channel<TransferTask> notifications)
    {
        var dispatcher = new Mock<IThreadDispatcher>();
        dispatcher.Setup(x => x.RunOnMainThreadAsync(It.IsAny<Func<Task>>()))
            .Returns<Func<Task>>(action => action());
        var record = await fixture.Manager.GetHistoryRecord(await profile.GetHash(Token), profile.Type, Token);
        Assert.IsNotNull(record);
        var item = new HistoryRecordVM(record);
        var rows = new HistoryRows();
        rows.Mutable.Add(item);
        using var feed = new HistoryTransferFeed(fixture.Queue, dispatcher.Object, (task, token) =>
        {
            rows.UpdateTransfer(task, out _);
            return Task.CompletedTask;
        }, Mock.Of<ILogger>());
        await foreach (var change in notifications.Reader.ReadAllAsync(Token))
            await feed.DispatchAsync(change, Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.IsTrue(item.IsUploading);
        Assert.IsTrue(item.IsUploadPending);
    }

    [TestMethod]
    public async Task MergedUpload_UsesNewRequestWhenOriginalFileIsGone()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var oldDir = Directory.CreateDirectory(Path.Combine(f.GetPersistentDir(), "old"));
        var newDir = Directory.CreateDirectory(Path.Combine(f.GetPersistentDir(), "new"));
        var oldPath = Path.Combine(oldDir.FullName, "same.txt");
        var newPath = Path.Combine(newDir.FullName, "same.txt");
        await File.WriteAllTextAsync(oldPath, "same contents", Token);
        await File.WriteAllTextAsync(newPath, "same contents", Token);
        var oldProfile = new FileProfile(oldPath);
        var newProfile = new FileProfile(newPath);
        Assert.AreEqual(await oldProfile.GetProfileId(Token), await newProfile.GetProfileId(Token));
        SetObjectField(f.Queue, "_isQueueStopped", true);
        var task = await f.Queue.EnqueueUpload(oldProfile, ct: Token);
        File.Delete(oldPath);
        var registration = typeof(HistoryTransferQueue).GetMethod("GetOrAddTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task<TransferTask>)registration.Invoke(f.Queue,
            [TransferType.Upload, newProfile, true, null, Token])!;
        await f.Queue.EnqueueUpload(oldProfile, ct: Token);
        var execute = typeof(HistoryTransferQueue).GetMethod("ExecuteTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)execute.Invoke(f.Queue, [task])!).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(TransferTaskStatus.Completed, await task.CompletionSource.Task.WaitAsync(Token));
        Assert.AreEqual(1, f.Uploads);
        Assert.IsTrue((await f.Db.HistoryRecords.SingleAsync(Token)).IsLocalFileReady);
    }

    [TestMethod]
    public async Task OrphanDetection_PreservesEditsDuringLocalConversion()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var first = new HistoryRecord
        {
            Type = ProfileType.Text,
            Hash = "FIRST",
            Timestamp = DateTime.UtcNow.AddMinutes(1),
            SyncStatus = HistorySyncStatus.Synced
        };
        var second = new HistoryRecord { Type = ProfileType.Text, Hash = "SECOND", SyncStatus = HistorySyncStatus.Synced };
        f.Db.AddRange(first, second);
        await f.Db.SaveChangesAsync(Token);
        f.SetupHistoryQuery();
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("offline"));
        Task edit = Task.CompletedTask;
        f.Manager.HistoryUpdated += record =>
        {
            if (record.Hash == first.Hash)
                edit = f.Manager.SetStarredAsync([HistoryRecordKey.From(second)], true, Token);
        };

        await f.CreateSyncer().SyncRangeAsync(token: Token);
        await edit;

        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(r => r.Hash == second.Hash, Token);
        Assert.IsTrue(saved.Stared);
        Assert.AreEqual(1, saved.Version);
        Assert.AreEqual(HistorySyncStatus.LocalOnly, saved.SyncStatus);
        Assert.AreEqual(0, f.Updates);
        Assert.AreEqual(0, f.Uploads);
    }

    [TestMethod]
    public async Task MissingRemoteAttachment_WithoutLocalDataBecomesLocalOnly()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new FileProfile(null, "remote.txt", new string('A', 64));
        var now = DateTime.UtcNow;
        f.Db.HistoryRecords.Add(new HistoryRecord
        {
            Type = ProfileType.File,
            Hash = await profile.GetHash(Token),
            Text = "remote.txt",
            IsLocalFileReady = false,
            SyncStatus = HistorySyncStatus.NeedSync,
            Stared = true,
            Version = 5,
            LastModified = now,
            LastAccessed = now
        });
        await f.Db.SaveChangesAsync(Token);
        await f.CreateSyncer().SyncOneAsync(await f.Db.HistoryRecords.SingleAsync(Token), Token);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(HistorySyncStatus.LocalOnly, saved.SyncStatus);
        Assert.IsFalse(saved.IsLocalFileReady);
        Assert.IsFalse(saved.IsDeleted);
        Assert.IsTrue(saved.Stared);
        Assert.AreEqual(5, saved.Version);
        Assert.AreEqual(now, saved.LastModified);
        Assert.AreEqual(0, f.Uploads);
    }

    [TestMethod]
    public async Task ImmediateRequestDuringHistoryShutdown_DoesNotWaitOnCancelledTask()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("promote while disabling history");
        await f.Manager.AddLocalProfile(profile, token: Token);
        SetObjectField(f.Queue, "_isQueueStopped", true);
        var queued = await f.Queue.EnqueueUpload(profile, ct: Token);
        Task? immediate = null;
        f.Queue.TaskStatusChanged += (_, task) =>
        {
            if (ReferenceEquals(task, queued) && task.Status == TransferTaskStatus.Cancelled && immediate is null)
                immediate = f.Queue.Upload(profile, ct: Token);
        };
        InvokeQueue(f.Queue, "CancelNonImmediateTasks");
        Assert.IsNotNull(immediate);
        await immediate.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(TransferTaskStatus.Cancelled, await queued.CompletionSource.Task.WaitAsync(Token));
        Assert.AreEqual(1, f.Uploads);
    }

    [TestMethod]
    public async Task PropertyConflictDeletion_NotifiesRemoval()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("remote deletion conflict");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Version = 2;
        record.SyncStatus = HistorySyncStatus.NeedSync;
        await f.Db.SaveChangesAsync(Token);
        f.RemoteRecord = record.ToHistoryRecordDto();
        f.RemoteRecord.Version = 1;
        var syncer = f.CreateSyncer();
        f.Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
            It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RemoteHistoryConflictException("deleted", new HistoryRecordUpdateDto
            {
                Version = 3,
                IsDelete = true,
                LastModified = record.LastModified
            }));
        var removed = Signal();
        f.Manager.HistoryRemoved += _ => removed.TrySetResult(true);
        await syncer.SyncOneAsync(record, Token);
        await removed.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.IsTrue(saved.IsDeleted);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
    }

    [TestMethod]
    public async Task QueueFailure_CompletesWaitingImmediateRetry()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("retry stopped by queue failure");
        await f.Manager.AddLocalProfile(profile, token: Token);
        SetObjectField(f.Queue, "_isQueueStopped", true);
        var waiting = Signal();
        f.Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("network failure"));
        f.Queue.TaskStatusChanged += (_, task) =>
        {
            if (task.Status == TransferTaskStatus.WaitForRetry)
                waiting.TrySetResult(true);
        };
        var immediate = f.Queue.Upload(profile, ct: Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        // Wait until retry registration finishes; the stopped queue cannot consume it.
        var pending = (Queue<TransferTask>)typeof(HistoryTransferQueue)
            .GetField("_pendingTasks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Queue)!;
        var queueLock = (Lock)typeof(HistoryTransferQueue)
            .GetField("_queueLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Queue)!;
        for (var i = 0; i < 100; i++)
        {
            lock (queueLock)
            {
                if (pending.Count != 0)
                    break;
            }
            await Task.Delay(10, Token);
        }
        InvokeQueue(f.Queue, "MarkAllQueuedTasksAsFailed");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => immediate.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [TestMethod]
    public async Task QueueFailure_CompletesRetryRegisteredAfterFailureSweep()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var first = new TextProfile("failure before queue stops");
        var second = new TextProfile("failure that stops queue");
        await f.Manager.AddLocalProfile(first, token: Token);
        await f.Manager.AddLocalProfile(second, token: Token);
        SetObjectField(f.Queue, "_consecutiveFailures", 3);
        var waiting = Signal();
        using var release = new ManualResetEventSlim();
        f.Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("network failure"));
        f.Queue.TaskStatusChanged += (_, task) =>
        {
            if (task.Status == TransferTaskStatus.WaitForRetry)
            {
                waiting.TrySetResult(true);
                release.Wait(Token);
            }
        };
        var delayed = Task.Run(() => f.Queue.Upload(first, ct: Token), Token);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => f.Queue.Upload(second, ct: Token).WaitAsync(TimeSpan.FromSeconds(5), Token));
        }
        finally
        {
            release.Set();
        }
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => delayed.WaitAsync(TimeSpan.FromSeconds(5), Token));

        f.Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HistoryRecordDto?)null);
        await f.Queue.ActiveTaskAddMutex.WaitAsync(Token);
        Task<TransferTask> forced;
        try
        {
            forced = f.Queue.EnqueueUpload(first, forceResume: true, ct: Token);
            InvokeQueue(f.Queue, "MarkAllQueuedTasksAsFailed");
        }
        finally
        {
            f.Queue.ActiveTaskAddMutex.Release();
        }
        var registered = await forced;
        Assert.AreEqual(TransferTaskStatus.Completed,
            await registered.CompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [TestMethod]
    [DataRow("text", false)]
    [DataRow("file", false)]
    [DataRow("size", false)]
    [DataRow("filter", false)]
    [DataRow("text", true)]
    public async Task BackgroundMetadataSync_RespectsFiltersBeforeContentFallback(string rule, bool remoteExists)
    {
        await using var f = await Fixture.CreateAsync(Token);
        Profile profile;
        if (rule == "text")
            profile = new TextProfile("filtered content");
        else
        {
            var path = Path.Combine(f.GetPersistentDir(), "private.txt");
            await File.WriteAllTextAsync(path, "filtered content", Token);
            profile = new FileProfile(path);
        }
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Version = 2;
        record.Stared = true;
        record.SyncStatus = HistorySyncStatus.NeedSync;
        await f.Db.SaveChangesAsync(Token);
        if (remoteExists)
        {
            f.RemoteRecord = record.ToHistoryRecordDto();
            f.RemoteRecord.Version = 1;
        }
        f.UserConfig.SetConfig(new SyncConfig
        {
            EnableUploadText = rule != "text",
            EnableUploadSingleFile = rule != "file",
            MaxFileByte = rule == "size" ? 1u : 20u * 1024 * 1024
        });
        if (rule == "filter")
            f.UserConfig.SetConfig(new FileFilterConfig { FileFilterMode = "WhiteList" });
        await f.CreateSyncer().SyncOneAsync(record, Token);
        await f.Queue.WaitAllTasks(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(0, f.Uploads);
        Assert.AreEqual(remoteExists ? 1 : 0, f.Updates);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(remoteExists ? HistorySyncStatus.Synced : HistorySyncStatus.LocalOnly, saved.SyncStatus);
        Assert.IsTrue(saved.Stared);
        Assert.IsTrue(saved.IsLocalFileReady);
    }

    [TestMethod]
    public async Task FullSync_AfterRemoteResetRestoresBothPendingAndPreviouslySyncedHistory()
    {
        await using var f = await Fixture.CreateAsync(Token);
        await f.Manager.AddLocalProfile(new TextProfile("pending"), token: Token);
        await f.Manager.AddLocalProfile(new TextProfile("previously synced"), token: Token);
        var previous = await f.Db.HistoryRecords.SingleAsync(r => r.Text == "previously synced", Token);
        previous.SyncStatus = HistorySyncStatus.Synced;
        previous.Title = "saved title";
        previous.Tags = ExpectedLocalTags;
        previous.Stared = true;
        previous.Pinned = true;
        await f.Db.SaveChangesAsync(Token);
        f.SetupHistoryQuery();
        f.Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HistoryRecordDto?)null);

        await f.CreateSyncer().SyncAllAsync(null, Token);

        Assert.AreEqual(2, f.Uploads);
        var records = await f.Db.HistoryRecords.AsNoTracking().ToListAsync(Token);
        Assert.HasCount(2, records);
        Assert.IsTrue(records.All(r => r.SyncStatus == HistorySyncStatus.Synced));
        var restored = records.Single(r => r.Text == previous.Text);
        Assert.AreEqual("saved title", restored.Title);
        CollectionAssert.AreEqual(ExpectedLocalTags, restored.Tags);
        Assert.IsTrue(restored.Stared && restored.Pinned);
    }

    [TestMethod]
    public async Task FullSync_UnusableAttachmentDoesNotHideTheNextPage()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var records = Enumerable.Range(1, HistoryQueryDto.PageSize + 1)
            .Select(i => new HistoryRecordDto { Type = ProfileType.Text, Hash = i.ToString("D64"), Text = $"text {i}" })
            .ToList();
        records[0].Type = ProfileType.File;
        records[0].Text = OperatingSystem.IsWindows() ? "report:2026.txt" : "invalid/name.txt";
        records[0].HasData = true;
        await f.Manager.SyncRemoteHistoryAsync([records[^1]], Token);
        f.Server.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), null, null, null, ProfileTypeFilter.All,
                null, null, false, It.IsAny<CancellationToken>()))
            .Returns((int page, DateTimeOffset? _, DateTimeOffset? _, DateTimeOffset? _, ProfileTypeFilter _,
                string? _, bool? _, bool _, CancellationToken _) =>
                Task.FromResult(records.Skip((page - 1) * HistoryQueryDto.PageSize).Take(HistoryQueryDto.PageSize)));
        records[^1].Title = "updated on second page";
        records[^1].Version++;
        await f.CreateSyncer().SyncAllAsync(null, Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        var saved = await f.Manager.GetHistory(Token);
        Assert.HasCount(records.Count, saved);
        Assert.AreEqual(records[^1].Title, saved.Single(r => r.Hash == records[^1].Hash).Title);
        var file = saved.Single(r => r.Type == ProfileType.File);
        Assert.AreEqual(records[0].Text, file.Text);
        Assert.IsFalse(file.IsLocalFileReady);
        Assert.AreEqual(HistorySyncStatus.Synced, file.SyncStatus);
        Assert.AreEqual(0, f.Uploads);
        f.Server.Verify(s => s.DownloadHistoryDataAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task PulledSyncedRecord_DoesNotScheduleAnUpload()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var runtime = new ConfigBase(Path.Combine(f.GetPersistentDir(), "runtime-pull.json"));
        runtime.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = true });
        using var session = new HistorySyncSession(f.Factory, runtime);
        _ = new HistorySyncer(f.Manager, f.Factory, Mock.Of<ILogger>(), f.Queue, runtime, session);
        var remote = new HistoryRecordDto
        {
            Type = ProfileType.Text,
            Text = "remote addition",
            Hash = new string('B', 64),
            Version = 1,
            CreateTime = DateTimeOffset.UtcNow,
            LastModified = DateTimeOffset.UtcNow,
            LastAccessed = DateTimeOffset.UtcNow
        };
        await f.Manager.SyncRemoteHistoryAsync([remote], Token);
        await f.Queue.WaitAllTasks(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        f.Server.Verify(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.AreEqual(0, f.Uploads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LocalUpload_CompletesWhenQueuedOrMerged(bool merge)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("confirmed filtered upload");
        await f.Manager.AddLocalProfile(profile, token: Token);
        f.UserConfig.SetConfig(new SyncConfig { EnableUploadText = false });
        var entered = Signal();
        var release = Signal();
        f.Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(Token);
                return f.RemoteRecord;
            });
        TransferTask? original = null;
        if (merge)
        {
            original = await f.Queue.EnqueueUpload(profile, ct: Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        }
        var confirmed = await f.Queue.EnqueueUpload(profile, forceResume: false, ct: Token);
        if (merge)
            Assert.AreSame(original, confirmed);
        release.TrySetResult(true);
        Assert.AreEqual(TransferTaskStatus.Completed,
            await confirmed.CompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.AreEqual(1, f.Uploads);
        Assert.AreEqual(HistorySyncStatus.Synced, (await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token)).SyncStatus);
    }

    [TestMethod]
    public async Task PromotedPendingUpload_SurvivesFailureSweepBeforeExecution()
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("promotion before execution claim");
        await f.Manager.AddLocalProfile(profile, token: Token);
        SetObjectField(f.Queue, "_isQueueStopped", true);
        var queued = await f.Queue.EnqueueUpload(profile, ct: Token);
        var registration = typeof(HistoryTransferQueue).GetMethod("GetOrAddTaskAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var promoted = await (Task<TransferTask>)registration.Invoke(f.Queue,
            [TransferType.Upload, profile, true, null, Token])!;
        Assert.AreSame(queued, promoted);
        InvokeQueue(f.Queue, "MarkAllQueuedTasksAsFailed");
        await f.Queue.Upload(profile, ct: Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.AreEqual(TransferTaskStatus.Completed, await promoted.CompletionSource.Task.WaitAsync(Token));
        Assert.AreEqual(1, f.Uploads);
    }

    [TestMethod]
    [DataRow("starred", -1)]
    [DataRow("pinned", 0)]
    [DataRow("deleted", 1)]
    public async Task RemoteMerge_UsesServerPropertiesWhenVersionsTie(string property, int minutes)
    {
        await using var f = await Fixture.CreateAsync(Token);
        var profile = new TextProfile("equal version edit");
        await f.Manager.AddLocalProfile(profile, token: Token);
        var record = await f.Db.HistoryRecords.SingleAsync(Token);
        record.Version = 10;
        f.RemoteRecord = record.ToHistoryRecordDto();
        record.Stared = property == "starred";
        record.Pinned = property == "pinned";
        record.IsDeleted = property == "deleted";
        record.LastModified = record.LastModified.AddMinutes(minutes);
        record.SyncStatus = HistorySyncStatus.NeedSync;
        await f.Db.SaveChangesAsync(Token);
        await f.Manager.SyncRemoteHistoryAsync([f.RemoteRecord], Token);
        await f.CreateSyncer().SyncNeedUpdateAsync(Token);
        var saved = await f.Db.HistoryRecords.AsNoTracking().SingleAsync(Token);
        Assert.AreEqual(f.RemoteRecord.Starred, saved.Stared);
        Assert.AreEqual(f.RemoteRecord.Pinned, saved.Pinned);
        Assert.AreEqual(f.RemoteRecord.IsDeleted, saved.IsDeleted);
        Assert.AreEqual(0, f.Updates);
        Assert.AreEqual(0, f.Uploads);
        Assert.AreEqual(HistorySyncStatus.Synced, saved.SyncStatus);
    }

    private static void InvokeQueue(HistoryTransferQueue queue, string method) =>
        typeof(HistoryTransferQueue).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(queue, null);

    private async Task WaitForDisposedAsync(CancellationTokenSource source)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                _ = source.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            await Task.Delay(10, Token);
        }
        Assert.Fail("The terminated transfer did not release its cancellation source.");
    }

    private sealed class HistoryEncryptionTarget : IEncryptionTarget
    {
        private EncryptionMode _mode = new(Enabled: true);
        public bool RequireEndToEndEncryption => true;
        public bool IsStorage => false;
        public Task<EncryptionMode> ReadModeAsync(CancellationToken token) => Task.FromResult(_mode);
        public Task<EncryptionChangeResult> InitializeModeAsync(EncryptionMode mode, CancellationToken token)
        {
            _mode = mode;
            return Task.FromResult(EncryptionChangeResult.Applied);
        }
    }

    private sealed class MemoryHistoryDbContext : HistoryDbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSqlite("Data Source=:memory:");
    }

    private sealed class Fixture : IProfileEnv, IAsyncDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("SyncClipboard-Retention-");
        private readonly SemaphoreSlim semaphore = new(1, 1);
        private readonly ScopeGuard application;
        public MemoryHistoryDbContext Db { get; } = new();
        public HistoryConfig Config { get; } = new() { HistoryRetentionMinutes = 60, MaxItemCount = 0 };
        public HistoryManager Manager { get; }
        public RuntimeHistoryConfig RuntimeConfig { get; } = new();
        public Mock<IRemoteClipboardServer> Remote { get; } = new();
        public Mock<IOfficialSyncServer> Server => Remote.As<IOfficialSyncServer>();
        public HistoryRecordDto? RemoteRecord { get; set; }
        public RemoteClipboardServerFactory Factory { get; }
        public HistoryTransferQueue Queue { get; }
        public int Uploads;
        public int Updates;
        public ConfigManager UserConfig { get; }
        private ConfigBase Runtime { get; }
        private HistorySyncSession Session { get; }
        private IDisposable? cleanupPause;

        private Fixture()
        {
            // Exercise real cleanup against SQLite without opening the application database or starting config listeners.
            Manager = (HistoryManager)RuntimeHelpers.GetUninitializedObject(typeof(HistoryManager));
            SetField("_dbContextFactory", HistoryTestDatabase.CreateFactory(Db));
            SetField("_dbSemaphore", semaphore);
            SetField("_profileEnv", this);
            SetField("_logger", Mock.Of<ILogger>());
            SetField("_historyConfig", Config);
            SetField("_runtimeHistoryConfig", RuntimeConfig);
            _ = Server;
            Factory = (RemoteClipboardServerFactory)RuntimeHelpers.GetUninitializedObject(typeof(RemoteClipboardServerFactory));
            SetObjectField(Factory, "_current", Remote.Object);
            SetObjectField(Factory, "_serverStateLock", RuntimeHelpers.GetUninitializedObject(typeof(Lock)));
            Server.Setup(x => x.GetHistoryByProfileIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(RemoteRecord));
            Server.Setup(x => x.UploadHistoryAsync(It.IsAny<HistoryRecordDto>(), It.IsAny<FileHashInfo?>(),
                It.IsAny<IProgress<HttpDownloadProgress>?>(), It.IsAny<CancellationToken>()))
                .Returns<HistoryRecordDto, FileHashInfo?, IProgress<HttpDownloadProgress>?, CancellationToken>((dto, _, _, _) =>
                {
                    Interlocked.Increment(ref Uploads);
                    RemoteRecord = dto;
                    return Task.FromResult(dto);
                });
            Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
                It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
                .Returns<ProfileType, string, HistoryRecordUpdateDto, CancellationToken>((_, _, dto, _) =>
                {
                    if (RemoteRecord is null)
                        throw new RemoteHistoryNotFoundException("missing");
                    Interlocked.Increment(ref Updates);
                    if (dto.Title is not null)
                        RemoteRecord.Title = dto.Title;
                    if (dto.Tags is not null)
                        RemoteRecord.Tags = [.. dto.Tags];
                    RemoteRecord.Version = dto.Version!.Value;
                    RemoteRecord.LastModified = dto.LastModified!.Value;
                    RemoteRecord.LastAccessed = dto.LastAccessed!.Value;
                    RemoteRecord.Starred = dto.Starred!.Value;
                    RemoteRecord.Pinned = dto.Pinned!.Value;
                    RemoteRecord.IsDeleted = dto.IsDelete ?? RemoteRecord.IsDeleted;
                    return Task.FromResult<HistoryRecordUpdateDto?>(RemoteRecord.ToUpdateDto());
                });
            var constructor = typeof(ConfigManager).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType != typeof(string));
            UserConfig = (ConfigManager)constructor.Invoke([null, null]);
            typeof(ConfigBase).GetProperty(nameof(ConfigBase.Path))!.SetValue(UserConfig, Path.Combine(root.FullName, "config.json"));
            Runtime = new ConfigBase(Path.Combine(root.FullName, "runtime.json"));
            Runtime.SetConfig(new RuntimeHistoryConfig { EnableSyncHistory = true });
            Session = new HistorySyncSession(Factory, Runtime);
            Queue = new HistoryTransferQueue(Mock.Of<ILogger>(), Factory, Manager, this, UserConfig, Runtime);
            application = UseApplication();
        }

        public void SetupMetadataUpdates(bool supportsTags, bool supportsTitle)
        {
            Server.Setup(x => x.SupportsHistoryTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(supportsTags);
            Server.Setup(x => x.SupportsHistoryTitleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(supportsTitle);
            Server.Setup(x => x.UpdateHistoryAsync(It.IsAny<ProfileType>(), It.IsAny<string>(),
                It.IsAny<HistoryRecordUpdateDto>(), It.IsAny<CancellationToken>()))
                .Returns<ProfileType, string, HistoryRecordUpdateDto, CancellationToken>((_, _, dto, _) =>
                {
                    Interlocked.Increment(ref Updates);
                    if (supportsTags)
                        RemoteRecord!.Tags = dto.Tags;
                    if (supportsTitle)
                        RemoteRecord!.Title = dto.Title;
                    return Task.FromResult<HistoryRecordUpdateDto?>(RemoteRecord!.ToUpdateDto());
                });
        }

        public void SetupHistoryQuery()
        {
            Server.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<ProfileTypeFilter>(), It.IsAny<string?>(), It.IsAny<bool?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns<int, DateTimeOffset?, DateTimeOffset?, DateTimeOffset?, ProfileTypeFilter, string?, bool?, bool, CancellationToken>(
                    (_, _, _, since, _, _, _, _, _) =>
                    {
                        IEnumerable<HistoryRecordDto> records = RemoteRecord is not null
                            && (!since.HasValue || RemoteRecord.LastModified >= since.Value) ? [RemoteRecord] : [];
                        return Task.FromResult(records);
                    });
        }

        public HistorySyncer CreateSyncer() =>
            new(Manager, Factory, Mock.Of<ILogger>(), Queue, Runtime, Session);

        public ScopeGuard UseApplication()
        {
            var previous = AppCore.TryGetCurrent();
            var services = new ServiceCollection().AddSingleton<IProfileEnv>(this).AddSingleton(UserConfig)
                .AddSingleton(Mock.Of<IThreadDispatcher>()).BuildServiceProvider();
            var app = (AppCore)RuntimeHelpers.GetUninitializedObject(typeof(AppCore));
            SetObjectField(app, "<Services>k__BackingField", services);
            SetObjectField(app, "<ConfigManager>k__BackingField", UserConfig);
            var current = typeof(AppCore).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!;
            current.SetValue(null, app);
            return new ScopeGuard(() =>
            {
                current.SetValue(null, previous);
                services.Dispose();
            });
        }

        private void SetField(string name, object value) => typeof(HistoryManager)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Manager, value);

        public static async Task<Fixture> CreateAsync(CancellationToken token)
        {
            var fixture = new Fixture();
            await fixture.Db.Database.OpenConnectionAsync(token);
            await fixture.Db.Database.EnsureCreatedAsync(token);
            fixture.cleanupPause = await fixture.Manager.PauseCleanupAsync(token);
            return fixture;
        }

        public string GetPersistentDir() => root.FullName;
        public string GetHistoryPersistentDir() => root.FullName;

        public async ValueTask DisposeAsync()
        {
            ((IDisposable)Session).Dispose();
            Queue.ClearQueue();
            Queue.Dispose();
            application.Dispose();
            cleanupPause?.Dispose();
            await Db.DisposeAsync();
            semaphore.Dispose();
            root.Delete(true);
        }
    }
}
