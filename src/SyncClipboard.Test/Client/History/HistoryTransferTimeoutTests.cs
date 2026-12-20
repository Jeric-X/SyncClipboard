using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Server.Core.Models;
using ILogger = SyncClipboard.Core.Interfaces.ILogger;

namespace SyncClipboard.Test.Client.History;

[TestClass]
public class HistoryTransferTimeoutTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("upload", false)]
    [DataRow("download", false)]
    [DataRow("lookup", false)]
    [DataRow("query", false)]
    [DataRow("upload", true)]
    [DataRow("download", true)]
    public async Task HistoryRequests_DistinguishConfiguredTimeoutFromCallerCancellation(string operation, bool cancel)
    {
        var token = TestContext.CancellationTokenSource.Token;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapMethods("/", ["PROPFIND"], () => Results.Ok());
        app.MapGet("/api/capabilities", () => new { historySync = true, historyTags = true, historyTitle = true });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapPost("/api/history", StallResponse);
        app.MapPost("/api/history/query", StallResponse);
        app.MapGet("/api/history/file", StallResponse);

        async Task StallResponse(HttpContext context)
        {
            await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        }

        app.MapGet("/api/history/file/data", async context =>
        {
            await context.Response.WriteAsync("partial", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        await app.StartAsync(token);

        var config = Mock.Of<IAppConfig>(c => c.AppStringId == "SyncClipboardTests/" && c.AppVersion == "1.0");
        using var adapter = new OfficialAdapter(Mock.Of<ILogger>(), config);
        adapter.SetConfig(new OfficialConfig { RemoteURL = app.Urls.Single() }, new SyncConfig { TimeOut = cancel ? 125u : 1u });
        await adapter.TestConfigurationAsync(token);

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "file");
            await File.WriteAllTextAsync(path, "original", token);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task request = operation switch
            {
                "upload" => adapter.UploadHistoryAsync(new HistoryRecordDto { Hash = "hash" },
                    new(path, new string('A', 64)), cancellationToken: caller.Token),
                "download" => adapter.DownloadHistoryDataAsync("file", path, cancellationToken: caller.Token),
                "lookup" => adapter.GetHistoryByProfileIdAsync("file", caller.Token),
                "query" => adapter.GetHistoryAsync(token: caller.Token),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (cancel)
                caller.Cancel();

            Task assertion = cancel
                ? Assert.ThrowsAsync<OperationCanceledException>(() => request)
                : Assert.ThrowsExactlyAsync<TimeoutException>(() => request);
            await assertion.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.AreEqual("original", await File.ReadAllTextAsync(path, token));
            Assert.IsEmpty(directory.GetFiles("*.download"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
