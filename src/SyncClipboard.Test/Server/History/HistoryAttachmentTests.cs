using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.Exceptions;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Server.Authentication;

namespace SyncClipboard.Test.Server.History;

[TestClass]
public class HistoryAttachmentTests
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

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearHistory_EmptiesOnlyTheOwnersClipboardAndRemovesItsAttachment(bool embedded)
    {
        await using var app = Configure(embedded);
        using var scope = app.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<SyncClipboardController>(scope.ServiceProvider);
        controller.ControllerContext = HistoryControllerContext.Create(Token);
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var source = Path.Combine(_host.Root, "file.bin");
        await File.WriteAllTextAsync(source, "payload", Token);
        var profile = await new FileProfile(source).ToProfileDto(Token);
        await using var stream = File.OpenRead(source);
        controller.Request.Body = stream;
        Assert.IsInstanceOfType<OkResult>(await controller.PutFileToFolder("file.bin", Token));
        Assert.IsInstanceOfType<OkResult>(await controller.PutSyncProfile(profile, Token));
        var saved = await history.GetRecentTransferFile(Owner, "file.bin", Token);
        Assert.IsNotNull(saved);
        var clipboard = app.Services.GetRequiredService<CurrentClipboardStore>();
        await clipboard.SaveAsync(Member, await new TextProfile("theirs").ToProfileDto(Token), Token);
        Assert.IsTrue((await clipboard.ReadAsync(Owner, Token)).HasData);
        var api = new HistoryController(history) { ControllerContext = HistoryControllerContext.Create(Token) };
        Assert.IsInstanceOfType<OkObjectResult>(await api.ClearAll(Token));
        var empty = await clipboard.ReadAsync(Owner, Token);
        Assert.AreEqual(ProfileType.Text, empty.Type);
        Assert.AreEqual(string.Empty, empty.Text);
        Assert.IsFalse(empty.HasData);
        Assert.IsFalse(File.Exists(saved));
        Assert.IsInstanceOfType<NotFoundResult>(await controller.GetFileFromFolder("file.bin", Token));

        await using var restarted = Configure(embedded);
        var reloaded = restarted.Services.GetRequiredService<CurrentClipboardStore>();
        Assert.AreEqual(empty, await reloaded.ReadAsync(Owner, Token));
        Assert.AreEqual("theirs", (await reloaded.ReadAsync(Member, Token)).Text);
    }

    [TestMethod]
    public async Task DeleteHistory_OnlyClearsClipboardWhenCurrentAttachmentIsDeleted()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var source = Path.Combine(_host.Root, "source.txt");
        await File.WriteAllTextAsync(source, "hello", Token);
        var group = new GroupProfile([source]);
        var transfer = await group.PrepareTransferData(Path.Combine(_host.Root, "client"), Token);
        Assert.IsNotNull(transfer);
        var controller = ActivatorUtilities.CreateInstance<SyncClipboardController>(scope.ServiceProvider);
        controller.ControllerContext = HistoryControllerContext.Create(Token);
        await using var body = File.OpenRead(transfer.Path);
        controller.Request.Body = body;
        Assert.IsInstanceOfType<OkResult>(await controller.PutFileToFolder(Path.GetFileName(transfer.Path), Token));
        Assert.IsInstanceOfType<OkResult>(await controller.PutSyncProfile(await group.ToProfileDto(Token), Token));
        var text = new string('中', 18000);
        var longText = new TextProfile(text);
        await history.AddProfile(Owner, longText, Token);
        var clipboard = app.Services.GetRequiredService<CurrentClipboardStore>();
        await history.Update(Owner, ProfileType.Text, await longText.GetHash(Token), new() { IsDelete = true }, Token);
        Assert.AreEqual(ProfileType.Group, (await clipboard.ReadAsync(Owner, Token)).Type);

        var hash = await group.GetHash(Token);
        await history.Update(Owner, ProfileType.Group, hash, new() { IsDelete = true }, Token);
        var current = await clipboard.ReadAsync(Owner, Token);
        Assert.AreEqual(ProfileType.Text, current.Type);
        Assert.AreEqual(string.Empty, current.Text);
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        Assert.IsFalse(Directory.Exists(Profile.QueryGetWorkingDir(env.GetUserHistoryDir(Owner), ProfileType.Group, hash)));
    }

    [TestMethod]
    public async Task RejectedHistoryUpload_DoesNotReplaceStoredAttachment()
    {
        await using var app = Configure(false);
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        var source = Path.Combine(_host.Root, "keep.bin");
        await File.WriteAllTextAsync(source, "valid", Token);
        var hash = await new FileProfile(source).GetHash(Token);
        var dto = new HistoryRecordDto { Type = ProfileType.File, Text = "keep.bin", Hash = "bad\0hash" };
        using var invalid = new MemoryStream("wrong"u8.ToArray());
        await Assert.ThrowsAsync<ArgumentException>(() => history.AddRecordDto(Owner, dto, null, invalid, Token));
        dto.Hash = hash;
        var folder = Profile.CreateWorkingDir(env.GetUserHistoryDir(Owner), dto.Type, hash);
        var original = Path.Combine(folder, dto.Text);
        File.Copy(source, original);
        await Assert.ThrowsAsync<HistoryTransferDataException>(() => history.AddRecordDto(Owner, dto, null, invalid, Token));
        Assert.AreEqual("valid", await File.ReadAllTextAsync(original, Token));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Path.Combine(env.GetUserDir(Owner), "uploads")));
    }
}
