using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Server.Authentication;
using System.Globalization;
using System.Net;

namespace SyncClipboard.Test.Client.RemoteServer;

[TestClass]
public class OfficialQuotaTests
{
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    private async Task<OfficialAdapter> ConnectAsync(WebApplication app)
    {
        await app.StartAsync(Token);
        var config = Mock.Of<IAppConfig>(c => c.AppStringId == "SyncClipboardTests/" && c.AppVersion == "1.0");
        var adapter = new OfficialAdapter(Mock.Of<ILogger>(), config);
        adapter.SetConfig(new OfficialConfig { RemoteURL = app.Urls.Single(), UserName = "owner", Password = "password" }, new());
        await adapter.TestConfigurationAsync(Token);
        return adapter;
    }

    [TestMethod]
    [DataRow("en-US", "This upload would exceed your storage quota",
        "This upload would exceed the server's storage quota", "Your history")]
    [DataRow("zh-CN", "本次上传将超出个人存储配额", "本次上传将超出服务器总存储配额", "历史记录")]
    public async Task QuotaErrors_ExplainTheLimitAndAllowRetry(string language, string personal, string server, string history)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        using var host = new AuthenticationTestHost();
        await using (var initial = host.Configure("owner", "password"))
        {
            using var db = host.OpenDatabase();
            db.Users.Single().PasswordChangeRequired = false;
            await db.SaveChangesAsync(Token);
        }
        await using var app = host.Configure("owner", "password");
        using var adapter = await ConnectAsync(app);
        using var scope = app.Services.CreateScope();
        var quota = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        var path = Path.Combine(host.Root, "file.bin");
        await File.WriteAllTextAsync(path, "hello", Token);
        var file = new FileProfile(path);
        var transfer = await file.PrepareTransferData(host.Root, Token);
        var dto = new HistoryRecordDto { Type = file.Type, Text = file.FileName, Hash = await file.GetHash(Token), HasData = true };
        Task Upload() => adapter.UploadHistoryAsync(dto, transfer, cancellationToken: Token);

        await quota.SaveInstanceAsync(new(0, new(4, 1)), Token);
        await AssertQuotaAsync<RemoteServerException>(Upload, personal);
        await quota.SaveInstanceAsync(new(4, new(0, 1)), Token);
        await AssertQuotaAsync<RemoteServerException>(Upload, server);
        await quota.SaveInstanceAsync(new(0, new(0, 1)), Token);
        await Upload();

        var text = await new TextProfile("clipboard").ToProfileDto(Token);
        await AssertQuotaAsync<HttpRequestException>(() => adapter.SetCurrentProfile(text, Token), history);
        await adapter.UpdateHistoryAsync(dto.Type, dto.Hash, new() { IsDelete = true }, Token);
        await adapter.SetCurrentProfile(text, Token);
        await adapter.UpdateHistoryAsync(text.Type, text.Hash, new() { IsDelete = true }, Token);
        var other = await new TextProfile("other").ToProfileDto(Token);
        await adapter.SetCurrentProfile(other, Token);
        Task Restore() => adapter.UpdateHistoryAsync(text.Type, text.Hash, new() { IsDelete = false }, Token);
        await AssertQuotaAsync<HttpRequestException>(Restore, history);
        await adapter.UpdateHistoryAsync(other.Type, other.Hash, new() { IsDelete = true }, Token);
        await Restore();
        await app.StopAsync(Token);
    }

    private static async Task AssertQuotaAsync<T>(Func<Task> operation, string expected) where T : Exception
    {
        var error = await Assert.ThrowsExactlyAsync<T>(operation);
        if (error is HttpRequestException httpError)
            Assert.AreEqual(HttpStatusCode.InsufficientStorage, httpError.StatusCode);
        Assert.StartsWith(expected, error.Message);
        Assert.DoesNotContain("{", error.Message);
    }

    [TestMethod]
    [DataRow(507, "not json")]
    [DataRow(507, "{}")]
    [DataRow(507, "{\"code\":42}")]
    [DataRow(507, "{\"code\":\"unknown\"}")]
    [DataRow(429, "{\"code\":\"user_quota_exceeded\"}")]
    [DataRow(503, "{\"code\":\"storage_unavailable\"}")]
    public async Task OtherFailures_KeepTheirOriginalErrors(int status, string body)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapMethods("/", ["PROPFIND"], () => Results.Ok());
        app.MapGet("/api/capabilities", () => new { historySync = true, historyTags = true, historyTitle = true });
        app.MapPost("/api/history", () => Results.Text(body, statusCode: status));
        app.MapPut("/SyncClipboard.json", () => Results.Text(body, statusCode: status));
        using var adapter = await ConnectAsync(app);

        var upload = await Assert.ThrowsExactlyAsync<RemoteServerException>(
            () => adapter.UploadHistoryAsync(new(), null, cancellationToken: Token));
        Assert.Contains(body, upload.Message);
        var clipboard = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => adapter.SetCurrentProfile(new(), Token));
        Assert.AreEqual(status, (int)clipboard.StatusCode!);
    }
}
