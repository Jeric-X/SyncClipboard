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
    public async Task Clipboard_ChargesArchiveAndExtractionOnlyAtCommitAndReusesAfterRestart(bool embedded)
    {
        await PrepareAccountAsync(embedded);
        var source = Path.Combine(_host.Root, "source.txt");
        await File.WriteAllTextAsync(source, "hello", Token);
        var group = new GroupProfile([source]);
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
            using var content = new StreamContent(File.OpenRead(transfer.Path));
            (await client.PutAsync("/file/" + dto.DataName, content, Token)).EnsureSuccessStatusCode();
            Assert.AreEqual(0L, await quota.GetInstanceUsedBytesAsync(Token));
            await AssertError(await client.PutAsJsonAsync(route, dto, Token), "user_quota_exceeded");
            Assert.AreEqual(0L, history.GetHistoryFileBytes(Owner, Token));
            Assert.IsNull(await history.GetByTypeAndHashAsync(Owner, dto.Type, dto.Hash, Token));
            Assert.AreEqual(original.Hash, (await client.GetFromJsonAsync<ProfileDto>(route, Token))?.Hash);

            await quota.SaveOverridesAsync(Owner, new(0, null), Token);
            await quota.SaveInstanceAsync(new(bytes - 1, new(0, 2)), Token);
            await AssertError(await client.PutAsJsonAsync(route, dto, Token), "instance_quota_exceeded");
            await quota.SaveInstanceAsync(new(bytes, new(0, 2)), Token);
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
    public async Task History_ValidatesBeforeCheckingAndCountsOnlyActiveRecords(bool embedded)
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
        await AssertError(await UploadAsync(client, file, "wrong"), "history_data_invalid", HttpStatusCode.UnprocessableEntity);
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
        await quota.SaveOverridesAsync(Owner, new(0, 0), Token);
        await AssertError(await UploadAsync(client, file, "hello"), "storage_unavailable", HttpStatusCode.ServiceUnavailable);
        await app.StopAsync(Token);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public async Task ClipboardRestore_ReusesStoredHashCasingForDownloadsAndUsage(bool embedded, bool fromHistory)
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

        async Task PutClipboard(ProfileDto dto)
        {
            using var content = new StringContent(data);
            (await client.PutAsync(fileRoute, content, Token)).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync("/SyncClipboard.json", dto, Token)).EnsureSuccessStatusCode();
        }

        if (fromHistory)
            (await UploadAsync(client, lower, data)).EnsureSuccessStatusCode();
        else
        {
            await PutClipboard(lower);
            Assert.AreEqual(file.Hash, (await client.GetFromJsonAsync<ProfileDto>("/SyncClipboard.json", Token))?.Hash);
        }

        using var db = _host.OpenDatabase();
        Assert.AreEqual(file.Hash, await db.HistoryRecords.Select(r => r.Hash).SingleAsync(Token));
        var directory = Profile.QueryGetWorkingDir(root, file.Type, file.Hash);
        Assert.AreEqual(directory, Directory.GetDirectories(root).Single());
        (await client.PatchAsJsonAsync(recordRoute, new { isDelete = true }, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(0L, await quota.GetUserUsedBytesAsync(Owner, Token));

        if (!fromHistory)
        {
            // v3.3.6 could store a lowercase hash received through the clipboard endpoint.
            await db.HistoryRecords.ExecuteUpdateAsync(s => s.SetProperty(r => r.Hash, lower.Hash), Token);
            directory = Profile.QueryGetWorkingDir(root, file.Type, lower.Hash);
        }

        await PutClipboard(fromHistory ? lower : file);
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
    public async Task Restore_ChargesOnlyGrowthAndNotifiesOnlyAfterCommit(bool embedded)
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

        await quota.SaveInstanceAsync(new(6, new(0, 1)), Token);
        var error = await Assert.ThrowsAsync<HistoryQuotaException>(() => Restore());
        Assert.AreEqual("instance_quota_exceeded", error.Code);
        Assert.AreEqual("old", await File.ReadAllTextAsync(target, Token));
        await quota.SaveInstanceAsync(new(7, new(0, 1)), Token);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER block_restore BEFORE UPDATE ON HistoryRecords
            BEGIN SELECT RAISE(ABORT, 'write failed'); END;
            """, Token);
        await Assert.ThrowsAsync<DbUpdateException>(() => Restore());
        var usage = scope.ServiceProvider.GetRequiredService<HistoryService>();
        Assert.AreEqual(usage.GetHistoryFileBytes(Owner, Token), await quota.GetInstanceUsedBytesAsync(Token));
        Assert.IsTrue(db.HistoryRecords.AsNoTracking().Single().IsDeleted);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER block_restore", Token);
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
