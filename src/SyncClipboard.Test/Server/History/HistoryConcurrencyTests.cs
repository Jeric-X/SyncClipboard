using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Shared.Profiles.Models;
using SyncClipboard.Test.Server.Authentication;

namespace SyncClipboard.Test.Server.History;

[TestClass]
public class HistoryConcurrencyTests
{
    private const string Owner = HistoryService.HARD_CODED_USER_ID;
    private const string Member = "member";
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool embedded) => embedded
        ? Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", false, "", false),
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "password", new AppSettings(), false)))
        : _host.Configure("owner", "password");

    private sealed class Upload(Func<Task> afterWrite) : TextProfile(new string('x', 12000))
    {
        public override async Task<ProfilePersistentInfo> Persist(string persistentDir, CancellationToken token)
        {
            var info = await base.Persist(persistentDir, token);
            await afterWrite();
            return info;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DuringFileWrite_IndependentReadersSeeOnlyCommittedHistory(bool embedded)
    {
        await using var app = Configure(embedded);
        var content = new string('m', 12000);
        var text = new TextProfile(content);
        var hash = await text.GetHash(Token);
        using (var seed = app.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ServerDbContext>();
            db.Users.Add(new() { UserId = Member, UserName = Member, PasswordHash = "unused", PasswordChangeRequired = false });
            db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
            await db.SaveChangesAsync(Token);
            await seed.ServiceProvider.GetRequiredService<HistoryService>().AddProfile(Member, text, Token);
        }

        var fileName = (await text.ToProfileDto(Token)).DataName;
        Assert.IsNotNull(fileName);
        using var writer = app.Services.CreateScope();
        var upload = new Upload(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var listScope = app.Services.CreateScope();
            var list = listScope.ServiceProvider.GetRequiredService<HistoryService>();
            Assert.AreEqual(hash, (await list.GetListAsync(Member, 1, 10, token: timeout.Token)).Single().Hash);
            Assert.IsEmpty(await list.GetListAsync(Owner, 1, 10, token: timeout.Token));
            Assert.AreEqual(0, (await list.GetStatisticsAsync(Owner, timeout.Token)).TotalCount);

            using var detailScope = app.Services.CreateScope();
            var detail = detailScope.ServiceProvider.GetRequiredService<HistoryService>();
            var record = await detail.GetByTypeAndHashAsync(Member, ProfileType.Text, hash.ToLowerInvariant(), timeout.Token);
            Assert.AreEqual(text.DisplayText, record?.Text);
            var path = await detail.GetRecentTransferFile(Member, fileName, timeout.Token);
            Assert.IsNotNull(path);
            Assert.AreEqual(content, await File.ReadAllTextAsync(path, timeout.Token));
        });
        await writer.ServiceProvider.GetRequiredService<HistoryService>().AddProfile(Owner, upload, Token);

        using var reader = app.Services.CreateScope();
        var statistics = await reader.ServiceProvider.GetRequiredService<HistoryService>().GetStatisticsAsync(Owner, Token);
        Assert.AreEqual(1, statistics.ActiveCount);
        Assert.AreEqual(0.01, statistics.TotalFileSizeMB);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DuringRestore_OtherUserCanWriteAndCleanupKeepsRestoredVersion(bool embedded)
    {
        await using var app = Configure(embedded);
        using var writer = app.Services.CreateScope();
        using var cleaner = app.Services.CreateScope();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        Task cleanup = Task.CompletedTask;
        var upload = new Upload(async () =>
        {
            cleanup = cleaner.ServiceProvider.GetRequiredService<HistoryService>().RemoveOutOfDateDeletedRecords(token);
            using var other = app.Services.CreateScope();
            var history = other.ServiceProvider.GetRequiredService<HistoryService>();
            await history.AddProfile(Member, new TextProfile(new string('m', 15000)), token);
        });
        var hash = await upload.GetHash(token);
        using (var seed = app.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ServerDbContext>();
            db.Users.Add(new() { UserId = Member, UserName = Member, PasswordHash = "unused", PasswordChangeRequired = false });
            db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
            db.HistoryRecords.Add(new()
            {
                UserId = Owner,
                Type = ProfileType.Text,
                Hash = hash,
                Version = 7,
                IsDeleted = true,
                LastModified = DateTime.UtcNow.AddDays(-31)
            });
            await db.SaveChangesAsync(token);
        }

        await writer.ServiceProvider.GetRequiredService<HistoryService>().AddProfile(Owner, upload, token);
        await cleanup;

        using var reader = app.Services.CreateScope();
        var service = reader.ServiceProvider.GetRequiredService<HistoryService>();
        var restored = await service.GetByTypeAndHashAsync(Owner, ProfileType.Text, hash, token);
        Assert.IsNotNull(restored);
        Assert.IsFalse(restored.IsDeleted);
        Assert.AreEqual(8, restored.Version);
        Assert.AreEqual(1, (await service.GetStatisticsAsync(Member, token)).ActiveCount);
        var quotas = reader.ServiceProvider.GetRequiredService<StorageQuotaService>();
        Assert.AreEqual(12000L, await quotas.GetUserUsedBytesAsync(Owner, token));
        Assert.AreEqual(15000L, await quotas.GetUserUsedBytesAsync(Member, token));
        Assert.AreEqual(27000L, await quotas.GetInstanceUsedBytesAsync(token));
    }

    [TestMethod]
    public async Task IndependentHosts_CanCommitHistoryWhileAnotherHostWritesFiles()
    {
        await using var embedded = Configure(true);
        using var otherHost = new AuthenticationTestHost();
        await using var standalone = otherHost.Configure("owner", "password");
        using var writer = embedded.Services.CreateScope();
        using var other = standalone.Services.CreateScope();
        var history = other.ServiceProvider.GetRequiredService<HistoryService>();
        var upload = new Upload(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await history.AddProfile(Owner, new TextProfile("standalone"), timeout.Token);
        });

        await writer.ServiceProvider.GetRequiredService<HistoryService>().AddProfile(Owner, upload, Token);
        Assert.AreEqual("standalone", (await history.GetListAsync(Owner, 1, 10, token: Token)).Single().Text);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancelledClear_DoesNotInterruptUploadOrBlockCleanupAndRetry(bool embedded)
    {
        await using var app = Configure(embedded);
        using var writer = app.Services.CreateScope();
        using var cleaner = app.Services.CreateScope();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        Task cleanup = Task.CompletedTask;
        var upload = new Upload(async () =>
        {
            using var request = app.Services.CreateScope();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var clear = request.ServiceProvider.GetRequiredService<HistoryService>().ClearAllAsync(Owner, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => clear);
            cleanup = cleaner.ServiceProvider.GetRequiredService<HistoryService>().CleanOrphanedFolders(token);
        });
        await writer.ServiceProvider.GetRequiredService<HistoryService>().AddProfile(Owner, upload, token);
        await cleanup;

        using var retry = app.Services.CreateScope();
        var history = retry.ServiceProvider.GetRequiredService<HistoryService>();
        var quotas = retry.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var clipboard = app.Services.GetRequiredService<CurrentClipboardStore>();
        var profile = await upload.ToProfileDto(token);
        await clipboard.SaveAsync(Owner, profile, token);
        var file = await history.GetRecentTransferFile(Owner, profile.DataName!, token);
        Assert.IsNotNull(file);
        Assert.AreEqual(12000L, new FileInfo(file).Length);
        Assert.AreEqual(12000L, await quotas.GetInstanceUsedBytesAsync(token));

        Assert.AreEqual(1, await history.ClearAllAsync(Owner, token));
        Assert.IsFalse(File.Exists(file));
        Assert.IsFalse((await clipboard.ReadAsync(Owner, token)).HasData);
        Assert.AreEqual(0L, await quotas.GetInstanceUsedBytesAsync(token));
    }
}
