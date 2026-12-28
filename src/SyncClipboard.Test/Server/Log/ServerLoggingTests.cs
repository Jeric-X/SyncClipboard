using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SyncClipboard.Server.Core.Log;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Test.Server.Authentication;

namespace SyncClipboard.Test.Server.Log;

[TestClass]
public class ServerLoggingTests
{
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private string[] ReadLogs() =>
        Directory.EnumerateFiles(Path.Combine(_host.Root, "server", "logs"), "*.log").Order().SelectMany(File.ReadLines).ToArray();

    [TestMethod]
    public async Task Operations_KeepAuditFieldsAndOmitInvalidIds()
    {
        var target = new string('A', 255);
        await using (var app = _host.Configure("owner", "password"))
        {
            var logger = app.Services.GetRequiredService<ILogger<ServerLoggingTests>>();
            logger.LogOperation("Owner_1-x", target, "create_user", "success");
            logger.LogOperation("@system", "invalid\n", "delete_cleanup", "success");
            logger.LogOperation("@local", null, "reset_owner", "success");
            logger.LogOperation("bad\ractor", target + "x", "create_user", "failure", "invalid");
        }

        var lines = ReadLogs().Where(line => line.Contains("Operation ")).ToArray();
        Assert.HasCount(4, lines);
        Assert.Contains($"actor=Owner_1-x target={target} operation=create_user result=success reason=ok", lines[0]);
        Assert.Contains("actor=@system target=null operation=delete_cleanup", lines[1]);
        Assert.Contains("actor=@local target=null operation=reset_owner", lines[2]);
        Assert.Contains("actor=@anonymous target=null operation=create_user result=failure reason=invalid", lines[3]);
    }

    [TestMethod]
    public async Task FailedCleanup_RecordsFailureWithoutInvalidAccountId()
    {
        const string id = "invalid\r\naccount-marker";
        await using (var app = _host.Configure("owner", "password"))
        {
            using var db = _host.OpenDatabase();
            db.Users.Add(new()
            {
                UserId = id,
                UserName = "member",
                PasswordHash = "unused",
                PasswordChangeRequired = false,
                State = UserState.Deleting
            });
            await db.SaveChangesAsync(Token);
            var deletions = app.Services.GetRequiredService<UserDeletionService>();
            await deletions.StartAsync(Token);
            await deletions.StopAsync(Token);
            Assert.AreEqual(UserState.DeletionFailed, db.Users.AsNoTracking().Single(u => u.UserId == id).State);
        }

        var log = string.Join(Environment.NewLine, ReadLogs());
        Assert.Contains("Cannot delete account null. Will retry at startup.", log);
        Assert.Contains("Could not reconcile storage for account null.", log);
        Assert.DoesNotContain("account-marker", log);
    }
}
