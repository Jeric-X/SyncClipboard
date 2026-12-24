using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Profiles;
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

    [TestMethod]
    public async Task MultipartUpload_CountsOnlyTheUploadingUsersFiles()
    {
        await using var app = _host.Configure("owner", "password");
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        db.Users.Add(new() { UserId = Member, UserName = Owner, PasswordHash = "unused", PasswordChangeRequired = false });
        await db.SaveChangesAsync(Token);
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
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

        Assert.AreEqual(0L, history.GetHistoryFileBytes(Owner, Token));
        Assert.AreEqual(7L, await history.GetInstanceHistoryFileBytesAsync(Token));
        await history.Update(Member, ProfileType.File, hash, new() { IsDelete = true }, Token);
        Assert.AreEqual(0L, await history.GetInstanceHistoryFileBytesAsync(Token));
    }

    [TestMethod]
    public async Task GroupAndLongText_CountStoredFilesAndReleaseOnDelete()
    {
        await using var app = _host.Configure("owner", "password");
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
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
        Assert.AreEqual(stored + Encoding.UTF8.GetByteCount(text), await history.GetInstanceHistoryFileBytesAsync(Token));
        await history.Update(Owner, ProfileType.Text, await longText.GetHash(Token), new() { IsDelete = true }, Token);
        Assert.AreEqual(stored, history.GetHistoryFileBytes(Owner, Token));

        var hash = await group.GetHash(Token);
        await history.Update(Owner, ProfileType.Group, hash, new() { IsDelete = true }, Token);
        Assert.AreEqual(0L, history.GetHistoryFileBytes(Owner, Token));
    }
}
