using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SyncClipboard.Test.Server.Storage;

[TestClass]
public class HistoryQuotaTests
{
    private const string Owner = HistoryService.HARD_CODED_USER_ID;
    private const string Member = "second";
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool embedded)
    {
        if (!embedded)
            return _host.Configure("owner", "password");

        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        return Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false),
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "password", new AppSettings(), false)));
    }

    private async Task PrepareAccountAsync(bool embedded)
    {
        await using var initial = Configure(embedded);
        using var setup = _host.OpenDatabase();
        setup.Users.Single().PasswordChangeRequired = false;
        await setup.SaveChangesAsync(Token);
    }

    private async Task<HttpClient> StartAsync(WebApplication app)
    {
        await app.StartAsync(Token);
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("owner:password"u8));
        return client;
    }

    private async Task AssertError(HttpResponseMessage response, string code, HttpStatusCode status = HttpStatusCode.InsufficientStorage)
    {
        using (response)
        {
            Assert.AreEqual(status, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.AreEqual((int)status, error.GetProperty("status").GetInt32());
            Assert.AreEqual(code, error.GetProperty("code").GetString());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Clipboard_LimitsTotalExtractionAndReusesAfterRestart(bool embedded)
    {
        await PrepareAccountAsync(embedded);
        var source = Path.Combine(_host.Root, "source.txt");
        var second = Path.Combine(_host.Root, "second.txt");
        await File.WriteAllTextAsync(source, "abc", Token);
        await File.WriteAllTextAsync(second, "de", Token);
        var group = new GroupProfile([source, second]);
        var transfer = await group.PrepareTransferData(Path.Combine(_host.Root, "client"), Token);
        Assert.IsNotNull(transfer);
        var dto = await group.ToProfileDto(Token) with { Size = 1 };
        var bytes = new FileInfo(transfer.Path).Length + 5;
        const string route = "/SyncClipboard.json";
        await using (var app = Configure(embedded))
        {
            using var client = await StartAsync(app);
            using var scope = app.Services.CreateScope();
            var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
            await quota.SaveInstanceAsync(new(bytes, new(bytes - 1, 2)), Token);
            var original = await new TextProfile("original").ToProfileDto(Token);
            (await client.PutAsJsonAsync(route, original, Token)).EnsureSuccessStatusCode();
            async Task UploadArchive()
            {
                using var content = new StreamContent(File.OpenRead(transfer.Path));
                (await client.PutAsync("/file/" + dto.DataName, content, Token)).EnsureSuccessStatusCode();
            }

            await UploadArchive();
            Assert.AreEqual(0L, await quota.GetInstanceUsedBytesAsync(Token));
            await AssertError(await client.PutAsJsonAsync(route, dto, Token), "user_quota_exceeded");
            Assert.AreEqual(0L, history.GetHistoryFileBytes(Owner, Token));
            Assert.IsNull(await history.GetByTypeAndHashAsync(Owner, dto.Type, dto.Hash, Token));
            Assert.AreEqual(original.Hash, (await client.GetFromJsonAsync<ProfileDto>(route, Token))?.Hash);

            await quota.SaveOverridesAsync(Owner, new(0, null), Token);
            await quota.SaveInstanceAsync(new(bytes - 1, new(0, 2)), Token);
            await UploadArchive();
            await AssertError(await client.PutAsJsonAsync(route, dto, Token), "instance_quota_exceeded");
            await quota.SaveInstanceAsync(new(bytes, new(0, 2)), Token);
            await UploadArchive();
            (await client.PutAsJsonAsync(route, dto, Token)).EnsureSuccessStatusCode();
            Assert.AreEqual(bytes, await quota.GetInstanceUsedBytesAsync(Token));
            await quota.SaveInstanceAsync(new(1, new(0, 1)), Token);
            await app.StopAsync(Token);
        }

        await using var restarted = Configure(embedded);
        using var retry = await StartAsync(restarted);
        (await retry.PutAsJsonAsync(route, dto, Token)).EnsureSuccessStatusCode();
        CollectionAssert.AreEqual(await File.ReadAllBytesAsync(transfer.Path, Token),
            await retry.GetByteArrayAsync("/file/" + dto.DataName, Token));
        using var reopened = restarted.Services.CreateScope();
        Assert.AreEqual(bytes, await reopened.ServiceProvider.GetRequiredService<StorageQuotaService>().GetInstanceUsedBytesAsync(Token));
        using var db = _host.OpenDatabase();
        Assert.AreEqual(2, db.HistoryRecords.Count());
        await restarted.StopAsync(Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PendingUpload_ChargesChunkedBytesAcrossRestartAndTransfersAtExactLimit(bool embedded)
    {
        await PrepareAccountAsync(embedded);
        var path = Path.Combine(_host.Root, "sample.bin");
        await File.WriteAllTextAsync(path, "hello", Token);
        var dto = await new FileProfile(path).ToProfileDto(Token);
        var route = "/file/" + dto.DataName;

        await using (var app = Configure(embedded))
        {
            using var client = await StartAsync(app);
            using var scope = app.Services.CreateScope();
            var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            await quota.SaveInstanceAsync(new(6, new(5, 1)), Token);
            client.DefaultRequestHeaders.TransferEncodingChunked = true;
            await AssertError(await client.PutAsync(route, new StringContent("hello!"), Token), "user_quota_exceeded");
            (await client.PutAsync(route, new StringContent("hello"), Token)).EnsureSuccessStatusCode();
            await AssertError(await client.PutAsync(route, new StringContent("!"), Token), "user_quota_exceeded");
            await quota.SaveOverridesAsync(Owner, new(0, null), Token);
            await AssertError(await UploadAsync(client, dto, "hello"), "instance_quota_exceeded");
            await app.StopAsync(Token);
        }

        await using var restarted = Configure(embedded);
        using var retry = await StartAsync(restarted);
        await AssertError(await retry.PutAsync(route, new StringContent("!!"), Token), "instance_quota_exceeded");
        (await retry.PutAsync("/file/other", new StringContent("!"), Token)).EnsureSuccessStatusCode();
        (await retry.PutAsJsonAsync("/SyncClipboard.json", dto, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual("hello", await retry.GetStringAsync(route, Token));
        await AssertError(await retry.PutAsync(route, new StringContent("!"), Token), "instance_quota_exceeded");
        (await retry.PatchAsJsonAsync("/api/history/File/" + dto.Hash, new { isDelete = true }, Token)).EnsureSuccessStatusCode();
        (await UploadAsync(retry, dto, "hello")).EnsureSuccessStatusCode();
        await restarted.StopAsync(Token);
    }

    [TestMethod]
    public async Task ReuseHistory_ReleasesOnlyMatchingDuplicateUpload()
    {
        await PrepareAccountAsync(false);
        await using var app = Configure(false);
        using var client = await StartAsync(app);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await quota.SaveInstanceAsync(new(15, new(0, 0)), Token);
        var path = Path.Combine(_host.Root, "sample.bin");
        await File.WriteAllTextAsync(path, "hello", Token);
        var dto = await new FileProfile(path).ToProfileDto(Token);
        var route = "/file/" + dto.DataName;
        (await UploadAsync(client, dto, "hello")).EnsureSuccessStatusCode();
        (await client.PutAsync(route, new StringContent("other"), Token)).EnsureSuccessStatusCode();
        (await client.PutAsync(route, new StringContent("hello"), Token)).EnsureSuccessStatusCode();

        (await client.PutAsJsonAsync("/SyncClipboard.json", dto, Token)).EnsureSuccessStatusCode();

        Assert.AreEqual("hello", await client.GetStringAsync(route, Token));
        (await client.PutAsync("/file/next", new StringContent("12345"), Token)).EnsureSuccessStatusCode();
        await AssertError(await client.PutAsync("/file/extra", new StringContent("!"), Token), "instance_quota_exceeded");
        await File.WriteAllTextAsync(path, "other", Token);
        var other = await new FileProfile(path).ToProfileDto(Token);
        (await client.PutAsJsonAsync("/SyncClipboard.json", other, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual("other", await client.GetStringAsync(route, Token));
        await app.StopAsync(Token);
    }

    private sealed class PausedStream() : MemoryStream("hello!"u8.ToArray())
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                return await base.ReadAsync(buffer[..5], cancellationToken);

            if (Position < Length)
            {
                Waiting.SetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task InFlightUpload_SharesCapacityUntilCanceled(bool embedded, bool crossAccount)
    {
        await using var app = Configure(embedded);
        using var scope = app.Services.CreateScope();
        using var db = _host.OpenDatabase();
        db.Users.Add(new() { UserId = Member, UserName = Member, PasswordHash = "unused", PasswordChangeRequired = false });
        db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
        await db.SaveChangesAsync(Token);
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await quota.SaveInstanceAsync(crossAccount ? new(5, new(0, 0)) : new(0, new(5, 0)), Token);

        var uploads = app.Services.GetRequiredService<PendingUploadStore>();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var body = new PausedStream();
        var writing = uploads.UploadAsync(Owner, "current", body, cancel.Token, history.UploadUsage);
        await body.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        uploads.CleanExpired(Owner, Token);

        using var other = app.Services.CreateScope();
        var competing = other.ServiceProvider.GetRequiredService<HistoryService>();
        async Task Upload()
        {
            using var stream = new MemoryStream("other"u8.ToArray());
            await uploads.UploadAsync(crossAccount ? Member : Owner, "other", stream, Token, competing.UploadUsage);
        }

        var error = await Assert.ThrowsAsync<HistoryQuotaException>(Upload);
        Assert.AreEqual(crossAccount ? "instance_quota_exceeded" : "user_quota_exceeded", error.Code);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => writing);
        await Upload();
    }

    [TestMethod]
    [DataRow("personal", "user_quota_exceeded")]
    [DataRow("instance", "instance_quota_exceeded")]
    [DataRow("committed", "instance_quota_exceeded")]
    public async Task InFlightUpload_UsesLatestBalanceForNextChunk(string change, string expected)
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        using var writer = app.Services.CreateScope();
        var quota = writer.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await quota.SaveInstanceAsync(new(12005, new(0, 0)), Token);

        var uploads = app.Services.GetRequiredService<PendingUploadStore>();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        using var stream = new PausedStream();
        var writing = uploads.UploadAsync(Owner, "current", stream, Token, history.UploadUsage);
        await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        if (change == "personal")
            await quota.SaveOverridesAsync(Owner, new(5, null), Token);
        else if (change == "instance")
            await quota.SaveInstanceAsync(new(5, new(0, 0)), Token);
        else
            await writer.ServiceProvider.GetRequiredService<HistoryService>()
                .AddProfile(Owner, new TextProfile(new string('x', 12000)), Token);

        stream.Resume.SetResult();
        var error = await Assert.ThrowsAsync<HistoryQuotaException>(() => writing);
        Assert.AreEqual(expected, error.Code);
        using var retry = new MemoryStream("hello"u8.ToArray());
        await uploads.UploadAsync(Owner, "retry", retry, Token, history.UploadUsage);
    }

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedCleanup_ReleasesSpaceAndRetriesOnlyConsumedUpload(bool blockManifest)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Unix directory permissions.");
            return;
        }

        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await quota.SaveInstanceAsync(new(5, new(0, 0)), Token);
        var store = app.Services.GetRequiredService<PendingUploadStore>();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        async Task Upload()
        {
            using var stream = new MemoryStream("hello"u8.ToArray());
            await store.UploadAsync(Owner, "file", stream, Token, history.UploadUsage);
        }

        await Upload();
        var lease = store.Acquire(Owner, "file", null, Token);
        Assert.IsNotNull(lease);
        var data = Path.GetDirectoryName(lease.File.Path)!;
        var blocked = blockManifest ? Path.GetDirectoryName(data)! : data;
        var mode = File.GetUnixFileMode(blocked);
        try
        {
            using (lease)
                File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            if (!File.Exists(lease.File.Path))
                Assert.Inconclusive("Process can bypass directory permissions.");
            Assert.IsNull(store.Acquire(Owner, "file", null, Token));
            await Upload();
        }
        finally
        {
            if (Directory.Exists(blocked))
                File.SetUnixFileMode(blocked, mode);
        }

        store.CleanExpired(Owner, Token);
        Assert.IsFalse(File.Exists(lease.File.Path));
        using var retry = store.Acquire(Owner, "file", null, Token);
        Assert.IsNotNull(retry);
        Assert.IsTrue(await retry.VerifyAsync(Token));
    }

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task PartialAccountDeletion_ReleasesDeletedUploadsWithoutRestart()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Unix directory permissions.");
            return;
        }

        await PrepareAccountAsync(false);
        using var db = _host.OpenDatabase();
        db.Users.Add(new()
        {
            UserId = Member,
            UserName = Member,
            PasswordHash = "unused",
            PasswordChangeRequired = false,
            State = UserState.Deleting
        });
        db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
        await db.SaveChangesAsync(Token);
        var root = Path.Combine(_host.Root, "server", "users", Member);
        var data = Directory.CreateDirectory(Path.Combine(root, "uploads", $"{Guid.NewGuid():N}.tmp", "data"));
        var file = Path.Combine(data.FullName, "partial");
        await File.WriteAllTextAsync(file, "hello", Token);

        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await quota.SaveInstanceAsync(new(5, new(0, 0)), Token);
        var mode = File.GetUnixFileMode(root);
        try
        {
            // The worker can delete the file but cannot remove the uploads directory.
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            using var client = await StartAsync(app);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (db.Users.Any(u => u.UserId == Member && u.State == UserState.Deleting))
                await Task.Delay(20, timeout.Token);
            if (!Directory.Exists(root))
                Assert.Inconclusive("Process can bypass directory permissions.");
            Assert.AreEqual(UserState.DeletionFailed, db.Users.AsNoTracking().Single(u => u.UserId == Member).State);
            Assert.IsFalse(File.Exists(file));
            (await client.PutAsync("/file/next", new StringContent("hello"), Token)).EnsureSuccessStatusCode();
            await app.StopAsync(Token);
        }
        finally
        {
            if (Directory.Exists(root))
                File.SetUnixFileMode(root, mode);
        }
    }

    [TestMethod]
    public async Task Restart_UnavailablePendingUsageBlocksGrowthUntilReadable()
    {
        await PrepareAccountAsync(false);
        using var db = _host.OpenDatabase();
        db.Users.Add(new() { UserId = Member, UserName = Member, PasswordHash = "unused", PasswordChangeRequired = false });
        db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
        await db.SaveChangesAsync(Token);
        var member = Directory.CreateDirectory(Path.Combine(_host.Root, "server", "users", Member));
        var blocked = Path.Combine(member.FullName, "uploads");
        await File.WriteAllTextAsync(blocked, "blocked", Token);

        await using var app = Configure(false);
        using var client = await StartAsync(app);
        await AssertError(await client.PutAsync("/file/next", new StringContent("x"), Token),
            "storage_unavailable", HttpStatusCode.ServiceUnavailable);
        File.Delete(blocked);
        (await client.PutAsync("/file/next", new StringContent("x"), Token)).EnsureSuccessStatusCode();
        await app.StopAsync(Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restart_ChargesInterruptedOrExpiredFileUntilCleanup(bool completed)
    {
        await using (var initial = Configure(false))
        {
            using var scope = initial.Services.CreateScope();
            var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            await quota.SaveInstanceAsync(new(5, new(0, 0)), Token);
            var root = initial.Services.GetRequiredService<ServerEnvProvider>().GetUserDir(Owner);
            var name = Guid.NewGuid().ToString("N") + (completed ? "" : ".tmp");
            var directory = Path.Combine(root, "uploads", name);
            var data = Directory.CreateDirectory(Path.Combine(directory, "data"));
            if (completed)
            {
                var manifest = new { FileName = "partial", TransferDataHash = new string('A', 64), CompletedAt = DateTimeOffset.UnixEpoch };
                await File.WriteAllTextAsync(Path.Combine(directory, "info.json"), JsonSerializer.Serialize(manifest), Token);
            }
            await File.WriteAllTextAsync(Path.Combine(data.FullName, "partial"), "x", Token);
        }

        await using var app = Configure(false);
        using var request = app.Services.CreateScope();
        var history = request.ServiceProvider.GetRequiredService<HistoryService>();
        var store = app.Services.GetRequiredService<PendingUploadStore>();
        async Task Upload()
        {
            using var stream = new MemoryStream("hello"u8.ToArray());
            await store.UploadAsync(Owner, "test", stream, Token, history.UploadUsage);
        }
        var error = await Assert.ThrowsAsync<HistoryQuotaException>(Upload);
        Assert.AreEqual("instance_quota_exceeded", error.Code);
        store.CleanExpired(Owner, Token);
        await Upload();
    }

    private async Task<HttpResponseMessage> UploadAsync(HttpClient client, ProfileDto dto, string data)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(dto.Type.ToString()), "type" },
            { new StringContent(dto.Hash), "hash" },
            { new StringContent(dto.Text), "text" },
            { new StringContent("1"), "size" },
            { new StringContent(data), "data", dto.Text }
        };
        return await client.PostAsync("/api/history", form, Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task History_ReservesBeforeValidationAndCountsOnlyActiveRecords(bool embedded)
    {
        await PrepareAccountAsync(embedded);
        await using var app = Configure(embedded);
        using var client = await StartAsync(app);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await quota.SaveInstanceAsync(new(20, new(4, 1)), Token);
        var path = Path.Combine(_host.Root, "file.bin");
        await File.WriteAllTextAsync(path, "hello", Token);
        var file = await new FileProfile(path).ToProfileDto(Token);
        var text = await new TextProfile("text").ToProfileDto(Token);
        var textRoute = "/api/history/Text/" + text.Hash;
        const string clipboard = "/SyncClipboard.json";
        await AssertError(await UploadAsync(client, file, "hello"), "user_quota_exceeded");
        await AssertError(await UploadAsync(client, file, "bad"), "history_data_invalid", HttpStatusCode.UnprocessableEntity);
        (await client.PutAsJsonAsync(clipboard, text, Token)).EnsureSuccessStatusCode();
        (await client.PatchAsJsonAsync(textRoute, new { pinned = true, starred = true }, Token)).EnsureSuccessStatusCode();
        await quota.SaveOverridesAsync(Owner, new(5, null), Token);
        await AssertError(await UploadAsync(client, file, "hello"), "history_limit_exceeded");
        (await client.PatchAsJsonAsync(textRoute, new { isDelete = true }, Token)).EnsureSuccessStatusCode();
        (await UploadAsync(client, file, "hello")).EnsureSuccessStatusCode();
        (await UploadAsync(client, file, "hello")).EnsureSuccessStatusCode();
        Assert.AreEqual(5L, await quota.GetInstanceUsedBytesAsync(Token));
        await AssertError(await client.PutAsJsonAsync(clipboard, text, Token), "history_limit_exceeded");
        using var stale = await client.PatchAsJsonAsync(textRoute, new { isDelete = false, version = 0 }, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
        await AssertError(await client.PatchAsJsonAsync(textRoute, new { isDelete = false }, Token), "history_limit_exceeded");
        using var db = _host.OpenDatabase();
        Assert.IsTrue(db.HistoryRecords.AsNoTracking().Single(r => r.Hash == text.Hash).IsDeleted);
        var fileRoute = "/api/history/File/" + file.Hash;
        (await client.PatchAsJsonAsync(fileRoute, new { isDelete = true }, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(0L, await quota.GetInstanceUsedBytesAsync(Token));
        (await client.PatchAsJsonAsync(textRoute, new { isDelete = false }, Token)).EnsureSuccessStatusCode();
        Assert.IsTrue(db.HistoryRecords.AsNoTracking().Single(r => !r.IsDeleted).Pinned);
        await db.UserStorageQuotas.ExecuteUpdateAsync(u => u.SetProperty(q => q.UsedBytes, (long?)null), Token);
        var next = await new TextProfile("next").ToProfileDto(Token);
        await AssertError(await client.PutAsJsonAsync(clipboard, next, Token), "history_limit_exceeded");
        await quota.SaveOverridesAsync(Owner, new(0, 0), Token);
        (await client.PutAsJsonAsync(clipboard, next, Token)).EnsureSuccessStatusCode();
        await quota.SaveInstanceAsync(new(0, new(0, 0)), Token);
        await AssertError(await UploadAsync(client, file, "hello"), "storage_unavailable", HttpStatusCode.ServiceUnavailable);
        await app.StopAsync(Token);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public async Task ClipboardRestore_NormalizesLowercaseHashForDownloadsAndUsage(bool embedded, bool fromHistory)
    {
        await PrepareAccountAsync(embedded);
        await using var app = Configure(embedded);
        using var client = await StartAsync(app);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var root = app.Services.GetRequiredService<ServerEnvProvider>().GetUserHistoryDir(Owner);
        var source = Path.Combine(_host.Root, "restore.bin");
        const string data = "hello";
        await File.WriteAllTextAsync(source, data, Token);
        var file = await new FileProfile(source).ToProfileDto(Token);
        var lower = file with { Hash = file.Hash.ToLowerInvariant() };
        var fileRoute = "/file/" + file.DataName;
        var recordRoute = "/api/history/File/" + file.Hash;

        async Task PutClipboard()
        {
            using var content = new StringContent(data);
            (await client.PutAsync(fileRoute, content, Token)).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync("/SyncClipboard.json", lower, Token)).EnsureSuccessStatusCode();
            Assert.AreEqual(file.Hash, (await client.GetFromJsonAsync<ProfileDto>("/SyncClipboard.json", Token))?.Hash);
        }

        if (fromHistory)
            (await UploadAsync(client, lower, data)).EnsureSuccessStatusCode();
        else
            await PutClipboard();

        using var db = _host.OpenDatabase();
        Assert.AreEqual(file.Hash, await db.HistoryRecords.Select(r => r.Hash).SingleAsync(Token));
        var directory = Profile.QueryGetWorkingDir(root, file.Type, file.Hash);
        Assert.AreEqual(directory, Directory.GetDirectories(root).Single());
        (await client.PatchAsJsonAsync(recordRoute, new { isDelete = true }, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(0L, await quota.GetUserUsedBytesAsync(Owner, Token));

        await PutClipboard();
        Assert.AreEqual(data, await client.GetStringAsync(fileRoute, Token));
        Assert.AreEqual(data, await client.GetStringAsync($"/api/history/File-{file.Hash}/data", Token));
        Assert.AreEqual(directory, Directory.GetDirectories(root).Single());
        Assert.AreEqual(5L, history.GetHistoryFileBytes(Owner, Token));
        Assert.AreEqual(5L, await quota.GetUserUsedBytesAsync(Owner, Token));

        (await client.PatchAsJsonAsync(recordRoute, new { isDelete = true }, Token)).EnsureSuccessStatusCode();
        Assert.IsEmpty(Directory.GetDirectories(root));
        Assert.AreEqual(0L, await quota.GetUserUsedBytesAsync(Owner, Token));
        await app.StopAsync(Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restore_ReservesCopyThenChargesOnlyGrowthAndNotifiesOnlyAfterCommit(bool embedded)
    {
        var source = Path.Combine(_host.Root, "source.bin");
        await File.WriteAllTextAsync(source, "hello", Token);
        var dto = await new FileProfile(source).ToProfileDto(Token);
        var directory = Profile.CreateWorkingDir(
            Path.Combine(_host.Root, "server", "users", Owner, "history"), dto.Type, dto.Hash);
        var target = Path.Combine(directory, dto.Text);
        await File.WriteAllTextAsync(target, "old", Token);
        await File.WriteAllTextAsync(Path.Combine(directory, "leftover"), "xx", Token);
        await using var app = Configure(embedded);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var incoming = new HistoryRecordDto { Hash = dto.Hash, Text = dto.Text, Type = dto.Type };
        using var db = _host.OpenDatabase();
        var deleted = incoming.ToEntity(Owner);
        deleted.IsDeleted = true;
        db.HistoryRecords.Add(deleted);
        await db.SaveChangesAsync(Token);

        var client = new Mock<ISyncClipboardClient>();
        var hub = new Mock<IHubContext<SyncClipboardHub, ISyncClipboardClient>>();
        hub.Setup(h => h.Clients.User(Owner)).Returns(client.Object);

        async Task Restore(bool cancel = false)
        {
            using var request = app.Services.CreateScope();
            var history = ActivatorUtilities.CreateInstance<HistoryService>(request.ServiceProvider, hub.Object);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            if (cancel)
            {
                var context = request.ServiceProvider.GetRequiredService<ServerDbContext>();
                context.SavingChanges += (_, _) => cancellation.Cancel();
            }

            await using var stream = File.OpenRead(source);
            await history.AddRecordDto(Owner, incoming, null, stream, cancellation.Token);
        }

        // Five bytes in history plus a five-byte staged copy, even when replacing the old file.
        await quota.SaveInstanceAsync(new(9, new(0, 1)), Token);
        var error = await Assert.ThrowsAsync<HistoryQuotaException>(() => Restore());
        Assert.AreEqual("instance_quota_exceeded", error.Code);
        Assert.AreEqual("old", await File.ReadAllTextAsync(target, Token));
        await quota.SaveInstanceAsync(new(10, new(0, 1)), Token);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER block_restore BEFORE UPDATE ON HistoryRecords
            BEGIN SELECT RAISE(ABORT, 'write failed'); END;
            """, Token);
        await Assert.ThrowsAsync<DbUpdateException>(() => Restore());
        var usage = scope.ServiceProvider.GetRequiredService<HistoryService>();
        Assert.AreEqual(usage.GetHistoryFileBytes(Owner, Token), await quota.GetInstanceUsedBytesAsync(Token));
        Assert.IsTrue(db.HistoryRecords.AsNoTracking().Single().IsDeleted);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER block_restore", Token);
        await quota.SaveInstanceAsync(new(12, new(0, 1)), Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Restore(cancel: true));
        Assert.AreEqual(usage.GetHistoryFileBytes(Owner, Token), await quota.GetInstanceUsedBytesAsync(Token));
        Assert.IsTrue(db.HistoryRecords.AsNoTracking().Single().IsDeleted);
        client.Verify(c => c.RemoteHistoryChanged(It.IsAny<HistoryRecordDto>()), Times.Never);
        await Restore();
        client.Verify(c => c.RemoteHistoryChanged(It.IsAny<HistoryRecordDto>()), Times.Once);
        Assert.AreEqual("hello", await File.ReadAllTextAsync(target, Token));
        Assert.AreEqual(7L, await quota.GetInstanceUsedBytesAsync(Token));
        Assert.IsFalse(db.HistoryRecords.AsNoTracking().Single().IsDeleted);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ConcurrentUploads_EnforcePersonalLimitsAndSettleInstanceUsage(bool embedded, bool crossAccount)
    {
        await using var app = Configure(embedded);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        using var db = _host.OpenDatabase();
        db.Users.Add(new() { UserId = Member, UserName = Member, PasswordHash = "unused", PasswordChangeRequired = false });
        db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
        await db.SaveChangesAsync(Token);
        await quota.SaveInstanceAsync(crossAccount ? new(16000, new(0, 0)) : new(0, new(16000, 0)), Token);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<string> WriteAsync(string user, char value)
        {
            using var writer = app.Services.CreateScope();
            var history = writer.ServiceProvider.GetRequiredService<HistoryService>();
            await start.Task.WaitAsync(Token);
            try
            {
                await history.AddProfile(user, new TextProfile(new string(value, 12000)), Token);
                return "ok";
            }
            catch (HistoryQuotaException ex)
            {
                return ex.Code;
            }
        }

        var first = WriteAsync(Owner, 'a');
        var second = WriteAsync(crossAccount ? Member : Owner, 'b');
        start.SetResult();
        var results = await Task.WhenAll(first, second);
        if (crossAccount)
        {
            // Both requests may have seen the same remaining instance capacity.
            Assert.Contains("ok", results);
            Assert.IsTrue(results.All(result => result is "ok" or "instance_quota_exceeded"));
            Assert.AreEqual("instance_quota_exceeded", await WriteAsync(Owner, 'c'));
        }
        else
        {
            Assert.Contains("ok", results);
            Assert.Contains("user_quota_exceeded", results);
        }

        var committed = results.Count(result => result == "ok");
        Assert.AreEqual(committed, db.HistoryRecords.Count());
        Assert.AreEqual(12000L * committed, await quota.GetInstanceUsedBytesAsync(Token));
    }
}
