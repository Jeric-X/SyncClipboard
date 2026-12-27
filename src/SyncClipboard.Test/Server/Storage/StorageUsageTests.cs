using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Shared.Profiles.Models;
using SyncClipboard.Test.Server.Authentication;
using SyncClipboard.Test.Server.History;
using System.Text;

namespace SyncClipboard.Test.Server.Storage;

[TestClass]
public class StorageUsageTests
{
    private const string Owner = HistoryService.HARD_CODED_USER_ID;
    private const string Member = "second";
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Configure(bool embedded) => embedded
        ? Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", false, "", false),
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "password", new AppSettings(), false)))
        : _host.Configure("owner", "password");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Startup_MeasuresOnlyMissingTotalsAfterUpgradeAndRestart(bool embedded)
    {
        var server = Path.Combine(_host.Root, "server");
        var data = Directory.CreateDirectory(Path.Combine(server, "data"));
        using (var legacy = new ServerDbContext())
        {
            legacy.Database.SetConnectionString($"Data Source={Path.Combine(data.FullName, "history.db")};Pooling=False");
            legacy.GetService<IMigrator>().Migrate("20261117053700_AddHistoryTitle");
            legacy.HistoryRecords.Add(new HistoryRecordEntity { UserId = Owner, Text = "legacy" });
            await legacy.SaveChangesAsync(Token);
        }

        var source = Directory.CreateDirectory(Path.Combine(server, "history", "File_old"));
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "a"), "old", Token);
        var root = Path.Combine(server, "users", Owner, "history");
        Directory.CreateDirectory(root);
        Assert.Throws<IOException>(() => Configure(embedded));
        Directory.Delete(root);
        await using (var app = Configure(embedded))
        {
            using var db = _host.OpenDatabase();
            using var scope = app.Services.CreateScope();
            var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            Assert.AreEqual(3L, await quotas.GetUserUsedBytesAsync(Owner, Token));
            Assert.AreEqual("legacy", db.HistoryRecords.Single().Text);
            db.Users.Add(new() { UserId = Member, UserName = "member", PasswordHash = "unused", PasswordChangeRequired = false });
            await db.SaveChangesAsync(Token);
            await Assert.ThrowsAsync<IOException>(() => quotas.GetInstanceUsedBytesAsync(Token));
            Assert.IsTrue(await quotas.SaveOverridesAsync(Member, new(1234, 12), Token));
        }

        var memberRoot = Directory.CreateDirectory(Path.Combine(server, "users", Member, "history"));
        await File.WriteAllTextAsync(Path.Combine(memberRoot.FullName, "leftover"), "data", Token);
        await File.WriteAllTextAsync(Path.Combine(root, "untracked"), "extra", Token);
        await using (var app = Configure(embedded))
        {
            using var scope = app.Services.CreateScope();
            var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
            var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            Assert.AreEqual(4L, await quotas.GetUserUsedBytesAsync(Member, Token));
            Assert.AreEqual(new UserQuotaOverrides(1234, 12), (await quotas.GetUserAsync(Member, Token))?.Overrides);
            Assert.AreEqual(7L, await quotas.GetInstanceUsedBytesAsync(Token));
            await history.CleanOrphanedFolders(Owner, Token);
            // Cleanup recounts the owner's remaining "extra" file, but leaves the member untouched.
            Assert.AreEqual(5L, await quotas.GetUserUsedBytesAsync(Owner, Token));
            Assert.AreEqual(9L, await quotas.GetInstanceUsedBytesAsync(Token));
        }

        await using var restarted = Configure(embedded);
        using var restartedScope = restarted.Services.CreateScope();
        var service = restartedScope.ServiceProvider.GetRequiredService<HistoryService>();
        var restartedQuotas = restartedScope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        Assert.AreEqual(9L, await restartedQuotas.GetInstanceUsedBytesAsync(Token));
        var text = new string('a', 12000);
        await service.AddProfile(Owner, new TextProfile(text), Token);
        Assert.AreEqual(12009L, await restartedQuotas.GetInstanceUsedBytesAsync(Token));
        await service.ClearAllAsync(Owner, Token);
        Assert.AreEqual(9L, await restartedQuotas.GetInstanceUsedBytesAsync(Token));
    }

    [TestMethod]
    public async Task Restart_PreservesZeroUntilManualRecalculation()
    {
        await using (var app = Configure(false))
        {
            var root = Directory.CreateDirectory(app.Services.GetRequiredService<IProfileEnv>().GetUserHistoryDir(Owner));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "untracked"), "data", Token);
        }

        await using var restarted = Configure(false);
        using var scope = restarted.Services.CreateScope();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        Assert.AreEqual(0L, await quotas.GetUserUsedBytesAsync(Owner, Token));
        Assert.AreEqual(4L, await quotas.RecalculateUsageAsync(Owner, Token));
    }

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task UnreadableSubdirectory_OnlyStatisticsReportPartialUsage()
    {
        if ((!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) || Environment.UserName == "root")
        {
            Assert.Inconclusive("Requires Unix directory permissions without root privileges.");
            return;
        }

        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var root = app.Services.GetRequiredService<IProfileEnv>().GetUserHistoryDir(Owner);
        var hidden = Directory.CreateDirectory(Path.Combine(root, "hidden")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "visible"), "abc", Token);
        await File.WriteAllTextAsync(Path.Combine(hidden, "file"), "data", Token);
        Assert.AreEqual(7L, await quotas.RecalculateUsageAsync(Owner, Token));
        var mode = File.GetUnixFileMode(hidden);
        try
        {
            File.SetUnixFileMode(hidden, UnixFileMode.None);
            Assert.AreEqual(3L, history.GetHistoryFileBytes(Owner, Token));
            await Assert.ThrowsAsync<IOException>(() => quotas.RecalculateUsageAsync(Owner, Token));
            Assert.AreEqual(7L, await quotas.GetUserUsedBytesAsync(Owner, Token));

            var logs = Directory.EnumerateFiles(Path.Combine(_host.Root, "server", "logs"), "*.log");
            var warning = logs.SelectMany(File.ReadLines).Single(line => line.Contains("Cannot measure history directory"));
            Assert.Contains(nameof(UnauthorizedAccessException), warning);
            Assert.DoesNotContain(root, warning);
        }
        finally
        {
            File.SetUnixFileMode(hidden, mode);
        }
    }

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task FailedDeletion_ChargesRemainingHistoryFiles()
    {
        if ((!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) || Environment.UserName == "root")
        {
            Assert.Inconclusive("Requires Unix directory permissions without root privileges.");
            return;
        }

        await using var app = Configure(false);
        using var db = _host.OpenDatabase();
        db.Users.Add(new()
        {
            UserId = Member,
            UserName = Member,
            PasswordHash = "unused",
            PasswordChangeRequired = false,
            State = UserState.Deleting
        });
        db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 17 });
        await db.SaveChangesAsync(Token);

        var root = app.Services.GetRequiredService<IProfileEnv>().GetUserHistoryDir(Member);
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "remaining"), "data", Token);
        var mode = File.GetUnixFileMode(root);
        try
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var deletions = app.Services.GetRequiredService<UserDeletionService>();
            await deletions.StartAsync(Token);
            await deletions.StopAsync(Token);
            Assert.AreEqual(UserState.DeletionFailed, db.Users.AsNoTracking().Single(u => u.UserId == Member).State);
            Assert.AreEqual(4L, db.UserStorageQuotas.AsNoTracking().Single(q => q.UserId == Member).UsedBytes);
        }
        finally
        {
            File.SetUnixFileMode(root, mode);
        }
    }

    [TestMethod]
    public void CancelledScan_StopsBeforeReadingTheDirectory()
    {
        var cancelled = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => HistoryDirectoryScanner.Measure(_host.Root, null, cancelled));
    }

    private sealed class PausedText(string text) : TextProfile(text)
    {
        public TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<ProfilePersistentInfo> Persist(string persistentDir, CancellationToken token)
        {
            var info = await base.Persist(persistentDir, token);
            Written.SetResult();
            await Resume.Task.WaitAsync(token);
            return info;
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task InstanceUsage_RemainsReadableDuringUpload(bool embedded, bool recalculate)
    {
        await using var app = Configure(embedded);
        using var writerScope = app.Services.CreateScope();
        using var readerScope = app.Services.CreateScope();
        var writer = writerScope.ServiceProvider.GetRequiredService<HistoryService>();
        var reader = readerScope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await writer.AddProfile(Owner, new TextProfile(new string('a', 12000)), Token);

        var profile = new PausedText(new string('b', 15000));
        var upload = writer.AddProfile(Owner, profile, Token);
        try
        {
            await Task.WhenAny(profile.Written.Task, upload).WaitAsync(Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            Assert.AreEqual(12000L, await reader.GetInstanceUsedBytesAsync(timeout.Token));
            if (recalculate)
                Assert.IsNotNull(await reader.RecalculateUsageAsync(Owner, timeout.Token));
        }
        finally
        {
            profile.Resume.SetResult();
            await upload;
        }

        // Concurrent changes can skew a scan. A repeat after the upload must reflect the settled files.
        if (recalculate)
            Assert.AreEqual(27000L, await reader.RecalculateUsageAsync(Owner, Token));
        Assert.AreEqual(27000L, await reader.GetInstanceUsedBytesAsync(Token));
    }

    private sealed class InterruptedText(string text, CancellationTokenSource cancellation) : TextProfile(text)
    {
        public override async Task<ProfilePersistentInfo> Persist(string persistentDir, CancellationToken token)
        {
            var info = await base.Persist(persistentDir, token);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return info;
        }
    }

    [TestMethod]
    public async Task CancelledUpload_CountsRemainingFilesUntilCleanup()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var profile = new InterruptedText(new string('x', 12000), cancellation);
        await Assert.ThrowsAsync<OperationCanceledException>(() => history.AddProfile(Owner, profile, cancellation.Token));
        Assert.AreEqual(12000L, history.GetHistoryFileBytes(Owner, Token));
        Assert.AreEqual(12000L, await quotas.GetInstanceUsedBytesAsync(Token));

        await history.CleanOrphanedFolders(Owner, Token);
        Assert.AreEqual(0L, await quotas.GetInstanceUsedBytesAsync(Token));
    }

    [TestMethod]
    public async Task MultipartUpload_CountsOnlyTheUploadingUsersFiles()
    {
        await using var app = _host.Configure("owner", "password");
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        db.Users.Add(new()
        {
            UserId = Member,
            UserName = Owner,
            PasswordHash = "unused",
            PasswordChangeRequired = false
        });
        db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
        await db.SaveChangesAsync(Token);
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await history.AddProfile(Owner, new TextProfile("站长"), Token);
        var source = Path.Combine(_host.Root, "sample.bin");
        await File.WriteAllTextAsync(source, "content", Token);
        var hash = await new FileProfile(source).GetHash(Token);
        for (var i = 0; i < 2; i++)
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent("File"), "type" },
                { new StringContent(hash), "hash" },
                { new StringContent("sample.bin"), "text" },
                { new StringContent("content"), "data", "sample.bin" }
            };
            var controller = new HistoryController(history) { ControllerContext = HistoryControllerContext.Create(Token, Member) };
            controller.Request.ContentType = form.Headers.ContentType!.ToString();
            controller.Request.Body = await form.ReadAsStreamAsync(Token);
            Assert.IsInstanceOfType<OkObjectResult>(await controller.Put(Token));
            Assert.AreEqual(7L, history.GetHistoryFileBytes(Member, Token));
        }

        Assert.AreEqual(0L, await quotas.GetUserUsedBytesAsync(Owner, Token));
        Assert.IsTrue(await quotas.SaveOverridesAsync(Member, new(500, 10), Token));
        Assert.AreEqual(7L, await quotas.GetUserUsedBytesAsync(Member, Token));
        Assert.AreEqual(7L, await quotas.GetInstanceUsedBytesAsync(Token));
        await history.Update(Member, ProfileType.File, hash, new() { IsDelete = true }, Token);
        Assert.AreEqual(new UserQuotaOverrides(500, 10), (await quotas.GetUserAsync(Member, Token))?.Overrides);
        Assert.AreEqual(0L, await quotas.GetUserUsedBytesAsync(Member, Token));
        Assert.AreEqual(0L, await quotas.GetInstanceUsedBytesAsync(Token));
    }

    [TestMethod]
    public async Task GroupDownload_CountsGeneratedArchiveAndReusesItWithoutWriting()
    {
        var root = Path.Combine(_host.Root, "server", "users", Owner, "history");
        var source = Path.Combine(_host.Root, "source.txt");
        await File.WriteAllTextAsync(source, "hello", Token);
        var hash = await new GroupProfile([source]).GetHash(Token);
        var directory = Profile.CreateWorkingDir(root, ProfileType.Group, hash);
        var stored = Path.Combine(directory, Path.GetFileName(source));
        File.Move(source, stored);

        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await history.AddProfile(Owner, new GroupProfile([stored], hash), Token);
        Assert.AreEqual(5L, await quotas.GetInstanceUsedBytesAsync(Token));

        var id = Profile.GetProfileId(ProfileType.Group, hash);
        var archive = await history.GetTransferDataByProfileId(Owner, id, Token);
        Assert.IsNotNull(archive);
        var expected = 5L + new FileInfo(archive.Path).Length;
        Assert.AreEqual(expected, await quotas.GetInstanceUsedBytesAsync(Token));

        var group = new GroupProfile([stored], hash, archive.Path, archive.Hash);
        var reused = await group.PrepareTransferData(root, _ => throw new IOException("Read-only storage"), Token);
        Assert.IsNotNull(reused);
        Assert.AreEqual(archive.Path, reused.Path);
        Assert.AreEqual(expected, await quotas.GetInstanceUsedBytesAsync(Token));
    }

    [TestMethod]
    public async Task GroupAndLongText_CountStoredFilesAndReleaseOnDelete()
    {
        await using var app = _host.Configure("owner", "password");
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var source = Path.Combine(_host.Root, "source.txt");
        await File.WriteAllTextAsync(source, "hello", Token);
        var group = new GroupProfile([source]);
        var transfer = await group.PrepareTransferData(Path.Combine(_host.Root, "client"), Token);
        Assert.IsNotNull(transfer);
        var stored = new FileInfo(transfer.Path).Length + new FileInfo(source).Length;
        var controller = ActivatorUtilities.CreateInstance<SyncClipboardController>(scope.ServiceProvider);
        controller.ControllerContext = HistoryControllerContext.Create(Token);
        await using var body = File.OpenRead(transfer.Path);
        controller.Request.Body = body;
        Assert.IsInstanceOfType<OkResult>(await controller.PutFileToFolder(Path.GetFileName(transfer.Path), Token));
        Assert.AreEqual(0L, history.GetHistoryFileBytes(Owner, Token));
        Assert.IsInstanceOfType<OkResult>(await controller.PutSyncProfile(await group.ToProfileDto(Token), Token));
        Assert.AreEqual(stored, history.GetHistoryFileBytes(Owner, Token));
        var text = new string('中', 18000);
        var longText = new TextProfile(text);
        await history.AddProfile(Owner, longText, Token);
        Assert.AreEqual(stored + Encoding.UTF8.GetByteCount(text), await quotas.GetInstanceUsedBytesAsync(Token));
        await history.Update(Owner, ProfileType.Text, await longText.GetHash(Token), new() { IsDelete = true }, Token);
        Assert.AreEqual(stored, history.GetHistoryFileBytes(Owner, Token));

        var hash = await group.GetHash(Token);
        await history.Update(Owner, ProfileType.Group, hash, new() { IsDelete = true }, Token);
        Assert.AreEqual(0L, history.GetHistoryFileBytes(Owner, Token));
        Assert.AreEqual(0L, await quotas.GetInstanceUsedBytesAsync(Token));
    }
}
