using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.Exceptions;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Server.Authentication;

namespace SyncClipboard.Test.Server.History;

[TestClass]
public class HistoryIsolationTests
{
    private const string Owner = HistoryService.HARD_CODED_USER_ID;
    private const string Member = "Member_19";
    private const string Name = "shared.bin";
    private readonly AuthenticationTestHost _host = new();
    private WebApplication _app = null!;
    private IServiceScope _scope = null!;
    private HistoryService _history = null!;
    private ServerDbContext _db = null!;
    private ServerEnvProvider _env = null!;

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestInitialize]
    public async Task Initialize()
    {
        _app = _host.Configure("owner", "password");
        _scope = _app.Services.CreateScope();
        _history = _scope.ServiceProvider.GetRequiredService<HistoryService>();
        _db = _scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        _env = _scope.ServiceProvider.GetRequiredService<ServerEnvProvider>();
        _db.Users.Add(new() { UserId = Member, UserName = Owner, PasswordHash = "unused", PasswordChangeRequired = false });
        _db.UserHistorySettings.Add(new() { UserId = Member });
        _db.UserStorageQuotas.Add(new() { UserId = Member, UsedBytes = 0 });
        await _db.SaveChangesAsync(Token);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _scope?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        _host.Dispose();
    }

    private HistoryController Controller(string userId) => new(_history)
    {
        ControllerContext = HistoryControllerContext.Create(Token, userId)
    };

    private async Task<string> Upload(string userId, string content)
    {
        var source = Path.Combine(_host.Root, Name);
        await File.WriteAllTextAsync(source, content, Token);
        var hash = await new FileProfile(source).GetHash(Token);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(userId == Owner ? Member : Owner), "userId" },
            { new StringContent("File"), "type" },
            { new StringContent(hash), "hash" },
            { new StringContent(Name), "text" },
            { new StringContent(content), "data", Name }
        };
        var controller = Controller(userId);
        controller.Request.ContentType = form.Headers.ContentType!.ToString();
        await using var body = await form.ReadAsStreamAsync(Token);
        controller.Request.Body = body;
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Put(Token));
        return hash;
    }

    private async Task<string> Download(string userId, string hash)
    {
        var result = await Controller(userId).GetTransferData($"File-{hash}", Token);
        Assert.IsInstanceOfType<FileStreamResult>(result);
        using var reader = new StreamReader(((FileStreamResult)result).FileStream);
        return await reader.ReadToEndAsync(Token);
    }

    private static T Value<T>(ActionResult<T> action)
    {
        Assert.IsInstanceOfType<OkObjectResult>(action.Result);
        var value = ((OkObjectResult)action.Result).Value;
        Assert.IsInstanceOfType<T>(value);
        return (T)value;
    }

    [TestMethod]
    public async Task DirectRequests_RequireOwnedRecordAndExactHash()
    {
        var ownerHash = await Upload(Owner, "owner data");
        var memberHash = await Upload(Member, "member data");
        var member = Controller(Member);
        var records = Value(await member.QueryHistory(new()));
        Assert.AreEqual(memberHash, records.Single().Hash);
        Assert.AreEqual("member data", await Download(Member, memberHash.ToLowerInvariant()));
        foreach (var hash in new[] { ownerHash, "_" + memberHash[1..], "%" })
        {
            Assert.IsInstanceOfType<NotFoundResult>((await member.Get($"File-{hash}", Token)).Result);
            Assert.IsInstanceOfType<NotFoundResult>(await member.GetTransferData($"File-{hash}", Token));
            Assert.IsInstanceOfType<NotFoundResult>(await member.Update(ProfileType.File, hash, new() { IsDelete = true }, Token));
        }
        Assert.AreEqual("owner data", await Download(Owner, ownerHash));
        Assert.AreEqual("member data", await Download(Member, memberHash));
    }

    [TestMethod]
    public async Task SameProfile_EditDeleteAndClearAffectOnlyCurrentUser()
    {
        var hash = await Upload(Owner, "same");
        Assert.AreEqual(hash, await Upload(Member, "same"));
        var member = Controller(Member);
        var owner = Controller(Owner);
        var update = new HistoryRecordUpdateDto { Title = "personal", Starred = true };
        Assert.IsInstanceOfType<OkObjectResult>(await member.Update(ProfileType.File, hash, update, Token));
        Assert.AreEqual("personal", Value(await member.Get($"File-{hash}", Token)).Title);
        Assert.IsNull(Value(await owner.Get($"File-{hash}", Token)).Title);
        Assert.AreEqual(1, Value(await member.GetStatistics(Token)).StarredCount);
        Assert.AreEqual(0, Value(await owner.GetStatistics(Token)).StarredCount);

        var delete = new HistoryRecordUpdateDto { IsDelete = true };
        Assert.IsInstanceOfType<OkObjectResult>(await member.Update(ProfileType.File, hash, delete, Token));
        Assert.AreEqual(1, Value(await member.GetStatistics(Token)).DeletedCount);
        Assert.IsNull(await _history.GetRecentTransferFile(Member, Name, Token));
        Assert.AreEqual("same", await Download(Owner, hash));

        await Upload(Member, "same");
        Assert.AreEqual("same", await Download(Member, hash));
        Assert.IsInstanceOfType<OkObjectResult>(await member.ClearAll(Token));
        var empty = Value(await member.GetStatistics(Token));
        Assert.AreEqual(0, empty.TotalCount);
        Assert.AreEqual(0d, empty.TotalFileSizeMB);
        Assert.AreEqual(1, Value(await owner.GetStatistics(Token)).ActiveCount);
        Assert.AreEqual("same", await Download(Owner, hash));
    }

    [TestMethod]
    public async Task MemberSettings_SaveAllFourValuesWithoutChangingOwnerPolicy()
    {
        var service = _scope.ServiceProvider.GetRequiredService<UserHistorySettingsService>();
        var controller = new HistorySettingsController(service, NullLogger<HistorySettingsController>.Instance)
        {
            ControllerContext = HistoryControllerContext.Create(Token, Member)
        };
        var settings = new UserHistorySettings
        {
            MaxSavedHistoryCount = 5,
            HistoryRetentionMinutes = 60,
            ProtectTaggedRecords = false,
            ProtectTitledRecords = false
        };
        Assert.IsInstanceOfType<NoContentResult>(await controller.Put(settings, Token));
        var saved = Value(await controller.Get(Token));
        Assert.AreEqual((5u, 60u, false, false), (saved.MaxSavedHistoryCount, saved.HistoryRetentionMinutes,
            saved.ProtectTaggedRecords, saved.ProtectTitledRecords));
        var owner = await service.GetAsync(Owner, Token);
        Assert.IsNotNull(owner);
        Assert.AreEqual((1000u, 0u, true, true), (owner.MaxSavedHistoryCount, owner.HistoryRetentionMinutes,
            owner.ProtectTaggedRecords, owner.ProtectTitledRecords));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AttachmentPaths_CannotReferToAnotherUsersFile(bool absolute)
    {
        var hash = await Upload(Owner, "original");
        var ownerPath = await _history.GetRecentTransferFile(Owner, Name, Token);
        Assert.IsNotNull(ownerPath);
        var directory = Profile.QueryGetWorkingDir(_env.GetUserHistoryDir(Member), ProfileType.File, hash);
        var path = absolute ? ownerPath : Path.GetRelativePath(directory, ownerPath);
        var incoming = new HistoryRecordDto { Hash = hash, Type = ProfileType.File, Text = path };
        using var body = new MemoryStream("replacement"u8.ToArray());
        await Assert.ThrowsExactlyAsync<HistoryTransferDataException>(() =>
            _history.AddRecordDto(Member, incoming, null, body, Token));
        Assert.AreEqual("original", await Download(Owner, hash));

        var stale = incoming.ToEntity(Member);
        stale.Text = Name;
        stale.TransferDataFile = path;
        stale.FilePaths = [path];
        _db.HistoryRecords.Add(stale);
        await _db.SaveChangesAsync(Token);
        Assert.IsNull(await _history.GetRecentTransferFile(Member, Name, Token));
        Assert.IsNull(await _history.GetTransferDataByProfileId(Member, $"File-{hash}", Token));
    }
}
