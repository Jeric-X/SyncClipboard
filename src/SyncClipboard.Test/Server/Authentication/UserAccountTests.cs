using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using System.Security.Claims;
using System.Text;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class UserAccountTests
{
    private readonly AuthenticationTestHost _host = new();
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;
    private DatabaseCredentialChecker _credentials = null!;
    private UserAccountService _accounts = null!;
    private UserStateService _states = null!;
    private ClaimsPrincipal _owner = null!;

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private WebApplication Open(bool embedded)
    {
        var app = embedded
            ? Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", false, "", false),
                db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "secret", new AppSettings(), false)))
            : _host.Configure("owner", "secret");
        _credentials = AuthenticationTestHost.Credentials(app);
        _accounts = app.Services.GetRequiredService<UserAccountService>();
        _states = app.Services.GetRequiredService<UserStateService>();
        _owner = Login("owner", _credentials.PasswordChangeRequired ? "secret" : "changed");
        if (_credentials.PasswordChangeRequired)
        {
            AssertStatus(403, () => _accounts.List(_owner, Token));
            CompleteSetup(_owner, "owner", "changed");
            _owner = Login("owner", "changed");
        }
        return app;
    }

    private ClaimsPrincipal Login(string name, string password)
    {
        var account = _credentials.Authenticate(null, name, password).Account;
        Assert.IsNotNull(account);
        var now = DateTimeOffset.UtcNow;
        var session = _credentials.StartWebSession(account, null, null, now, now.AddDays(1), Encoding.UTF8.GetByteCount(password), Token);
        Assert.IsNotNull(session);
        var identity = WebAuthentication.CreateIdentity(WebAuthentication.Cookie, account);
        identity.AddClaim(new Claim(ClaimTypes.Sid, session));
        return new ClaimsPrincipal(identity);
    }

    private void CompleteSetup(ClaimsPrincipal actor, string name, string password)
    {
        using var db = _host.OpenDatabase();
        var (result, _) = _credentials.SetInitialCredentials(db, actor.GetUserId(),
            actor.FindFirstValue(WebAuthentication.CredentialVersionClaim), actor.FindFirstValue(ClaimTypes.Sid),
            null, name, password, Token);
        Assert.AreEqual(CredentialChangeResult.Success, result);
    }

    private static void AssertStatus(int status, Action action) =>
        Assert.AreEqual(status, Assert.Throws<UserManagementException>(action).Status);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_UsesExactNamesAndPortableIds_WithIndependentDefaults(bool embedded)
    {
        await using var app = Open(embedded);
        using var db = _host.OpenDatabase();
        db.UserHistorySettings.Single().MaxSavedHistoryCount = 12;
        db.SaveChanges();

        string?[] invalidNames = [null, " ", "a:b", "a\nb", " a", "b ", "a\u200Bb", "a\u200Db", "a\uFEFFb",
            "\u2800", "a\u2800b", "\u2065", "a\u17B4b", "a\uFFF8b", "a\U000E0FFFb",
            "\u115F", "\u1160", "a\u115Fb", "a\u1160b",
            "\u3164", "\uFFA0", "a\u3164b", "a\uFFA0b", "a\u034Fb", "a\uFE0Fb", "a\U000E0100b", new string('a', 65)];
        foreach (var invalid in invalidNames)
            AssertStatus(400, () => _accounts.Create(_owner, invalid, Token));
        var (first, firstPassword) = _accounts.Create(_owner, "Alice", Token);
        Assert.AreEqual("alice", first.UserId);
        var names = new[] { "alice", "alice", "小猫/🐾", "I 🐱-/1_", "X", "CON", "lpt3" };
        var created = await Task.WhenAll(names.Select(name => Task.Run(() =>
        {
            try
            {
                return _accounts.Create(_owner, name, Token).User;
            }
            catch (UserManagementException ex) when (name == "alice" && ex.Code == "username_taken" && ex.Status == 409)
            {
                return null;
            }
        }, Token)));
        var ids = created.OfType<UserSummary>().ToDictionary(u => u.UserName, u => u.UserId);
        Assert.HasCount(names.Length - 1, ids);
        Assert.StartsWith("alice", ids["alice"]);
        Assert.AreEqual(6, ids["alice"].Length);
        Assert.AreEqual(6, ids["小猫/🐾"].Length);
        Assert.AreEqual("i-1_", ids["I 🐱-/1_"]);
        Assert.AreEqual("x", ids["X"]);
        Assert.AreEqual(4, ids["CON"].Length);
        Assert.AreEqual(5, ids["lpt3"].Length);

        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        foreach (var id in ids.Values.Append("alice"))
        {
            var directory = Directory.CreateDirectory(env.GetUserHistoryDir(id));
            using var marker = File.Open(Path.Combine(directory.FullName, "marker"), FileMode.CreateNew);
        }
        var settings = db.UserHistorySettings.Single(s => s.UserId == "alice");
        Assert.AreEqual(1000u, settings.MaxSavedHistoryCount);
        Assert.AreEqual(0u, settings.HistoryRetentionMinutes);
        Assert.IsTrue(settings.ProtectTaggedRecords && settings.ProtectTitledRecords);
        var quota = db.UserStorageQuotas.Single(q => q.UserId == "alice");
        Assert.AreEqual(0L, quota.UsedBytes);
        Assert.IsNull(quota.MaxHistoryCount);
        Assert.IsNull(quota.MaxStorageBytes);
        Assert.IsFalse(first.IsOwner);
        Assert.IsTrue(first.PasswordChangeRequired);
        Assert.IsFalse(_credentials.CanUseBasic("alice", first.Revision, true));

        CompleteSetup(Login("Alice", firstPassword), "Renamed", "new-password");
        var renamed = _accounts.List(_owner, Token).Single(u => u.UserName == "Renamed");
        Assert.AreEqual("alice", renamed.UserId);
        Assert.IsTrue(File.Exists(Path.Combine(env.GetUserHistoryDir(renamed.UserId), "marker")));
        Assert.AreNotEqual(renamed.UserId, _accounts.Create(_owner, "Alice", Token).User.UserId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_ExhaustsShortSuffixesAcrossAllStatesAndIdCases(bool embedded)
    {
        await using var app = Open(embedded);
        using var db = _host.OpenDatabase();
        foreach (var id in "abcdefghijklmnopqrstuvwxyz0123456789-".Select(c => "A" + c).Append("A"))
        {
            db.Users.Add(new UserEntity
            {
                UserId = id,
                UserName = id,
                PasswordHash = "unused",
                PasswordChangeRequired = true,
                State = UserState.Disabled
            });
        }
        db.SaveChanges();
        Assert.AreEqual("a_", _accounts.Create(_owner, "a", Token).User.UserId);
        var extended = _accounts.Create(_owner, "a🐾", Token).User.UserId;
        Assert.StartsWith("a", extended);
        Assert.AreEqual(3, extended.Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_StartsAtZeroAndLeavesOrphansForCleanup(bool embedded)
    {
        await using var app = Open(embedded);
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        var directory = Directory.CreateDirectory(Path.Combine(env.GetUserHistoryDir("member"), "File_old"));
        var path = Path.Combine(directory.FullName, "restored");
        File.WriteAllBytes(path, [1, 2, 3]);
        using var db = _host.OpenDatabase();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER fail_usage BEFORE INSERT ON UserStorageQuotas
            BEGIN SELECT RAISE(ABORT, 'failed'); END
            """);
        Assert.Throws<DbUpdateException>(() => _accounts.Create(_owner, "Member", Token));
        Assert.AreEqual(1, db.Users.Count());
        Assert.AreEqual(1, db.UserHistorySettings.Count());
        Assert.AreEqual(1, db.UserStorageQuotas.Count());
        db.Database.ExecuteSqlRaw("DROP TRIGGER fail_usage");

        var (user, password) = _accounts.Create(_owner, "Member", Token);
        Assert.AreEqual("member", user.UserId);
        Assert.AreEqual(0L, db.UserStorageQuotas.AsNoTracking().Single(q => q.UserId == "member").UsedBytes);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.IsFalse(db.HistoryRecords.Any(r => r.UserId == "member"));

        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await history.AddProfile("member", new TextProfile(new string('a', 12000)), Token);
        Assert.AreEqual(12000L, await quotas.GetUserUsedBytesAsync("member", Token));
        await history.CleanOrphanedFolders("member", Token);
        Assert.IsFalse(Directory.Exists(directory.FullName));
        Assert.AreEqual(12000L, await quotas.GetUserUsedBytesAsync("member", Token));
        Assert.AreEqual(12000L, await quotas.GetInstanceUsedBytesAsync(Token));

        Directory.CreateDirectory(directory.FullName);
        File.WriteAllBytes(path, [4, 5]);
        var disabled = _states.ChangeState(_owner, user.UserId, user.Revision, UserState.Disabled, Token);
        AssertStatus(409, () => _accounts.Create(_owner, "Member", Token));
        var deletion = _states.ChangeState(_owner, user.UserId, disabled, UserState.Deleting, Token);
        await app.Services.GetRequiredService<UserDeletionService>().ScheduleAsync(user.UserId, deletion).WaitAsync(Token);
        var (replacement, _) = _accounts.Create(_owner, "Member", Token);
        Assert.AreEqual(user.UserId, replacement.UserId);
        Assert.AreNotEqual(user.Revision, replacement.Revision);
        Assert.IsFalse(File.Exists(path));
        Assert.AreEqual(0L, db.UserStorageQuotas.AsNoTracking().Single(q => q.UserId == "member").UsedBytes);
        Assert.IsNull(_credentials.Authenticate(null, "Member", password).Account);
        AssertStatus(412, () => _accounts.ResetPassword(_owner, user.UserId, user.Revision, Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearHistory_AfterReusingAnOrphanFolder_KeepsUsageAtZero(bool embedded)
    {
        await using var app = Open(embedded);
        var env = app.Services.GetRequiredService<ServerEnvProvider>();
        var profile = new TextProfile(new string('a', 12000));
        var directory = Profile.CreateWorkingDir(env.GetUserHistoryDir("member"), profile.Type, await profile.GetHash(Token));
        File.WriteAllBytes(Path.Combine(directory, "leftover"), [1, 2, 3]);

        var id = _accounts.Create(_owner, "Member", Token).User.UserId;
        using var scope = app.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
        var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        await history.AddProfile(id, profile, Token);
        await history.CleanOrphanedFolders(id, Token);
        Assert.AreEqual(12003L, history.GetHistoryFileBytes(id, Token));

        await history.ClearAllAsync(id, Token);
        Assert.AreEqual(0L, await quotas.GetUserUsedBytesAsync(id, Token));
        Assert.AreEqual(0L, await quotas.GetInstanceUsedBytesAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Restart_InitializesVersionsOnDemandAndRejectsStaleWrites(bool embedded)
    {
        string disabled;
        UserSummary other;
        string password;
        await using (var app = Open(embedded))
        {
            var (user, temporaryPassword) = _accounts.Create(_owner, "member", Token);
            password = temporaryPassword;
            disabled = _states.ChangeState(_owner, "member", user.Revision, UserState.Disabled, Token);
            other = _accounts.Create(_owner, "other", Token).User;
        }

        await using var restarted = Open(embedded);
        AssertStatus(412, () => _accounts.ResetPassword(_owner, "other", other.Revision, Token));
        var users = _accounts.List(_owner, Token);
        CollectionAssert.AreEqual(users, _accounts.List(_owner, Token));
        var member = users.Single(u => u.UserId == "member");
        Assert.AreEqual(UserState.Disabled, member.State);
        Assert.AreNotEqual(disabled, member.Revision);
        AssertStatus(412, () => _states.ChangeState(_owner, "member", disabled, UserState.Enabled, Token));
        AssertStatus(409, () => _accounts.ResetPassword(_owner, "member", member.Revision, Token));
        Assert.IsNull(_credentials.Authenticate(null, "member", password).Account);
        _states.ChangeState(_owner, "member", member.Revision, UserState.Enabled, Token);
        Login("member", password);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reset_RequiresCurrentOwnerAndRevokesOnlyOnCommit(bool embedded)
    {
        await using var app = Open(embedded);
        var (created, password) = _accounts.Create(_owner, "member", Token);
        CompleteSetup(Login("member", password), "member", "permanent");
        var member = Login("member", "permanent");
        AssertStatus(403, () => _accounts.List(member, Token));
        AssertStatus(403, () => _accounts.Create(member, "third", Token));
        AssertStatus(403, () => _accounts.ResetPassword(member, "missing", "unknown", Token));
        AssertStatus(404, () => _accounts.ResetPassword(_owner, "missing", "unknown", Token));
        AssertStatus(403, () => _accounts.ResetPassword(_owner, _owner.GetUserId(), "unknown", Token));
        AssertStatus(412, () => _accounts.ResetPassword(_owner, "member", created.Revision, Token));

        var revision = _accounts.List(_owner, Token).Single(u => !u.IsOwner).Revision;
        var sid = member.FindFirstValue(ClaimTypes.Sid);
        var session = _credentials.GetWebSessionRevocation("member", revision, sid, DateTimeOffset.UtcNow);
        using var db = _host.OpenDatabase();
        db.UserHistorySettings.Single(s => s.UserId == "member").MaxSavedHistoryCount = 77;
        db.SaveChanges();
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER fail_reset BEFORE UPDATE ON Users
            BEGIN SELECT RAISE(ABORT, 'failed'); END
            """);
        Assert.Throws<SqliteException>(() => _accounts.ResetPassword(_owner, "member", revision, Token));
        Assert.IsFalse(session.IsCancellationRequested);
        Assert.IsNotNull(_credentials.Authenticate(null, "member", "permanent", useBasicCache: true).Account);
        db.Database.ExecuteSqlRaw("DROP TRIGGER fail_reset");
        var (reset, temporaryPassword) = _accounts.ResetPassword(_owner, "member", revision, Token);
        Assert.IsTrue(session.IsCancellationRequested);
        Assert.IsNull(_credentials.Authenticate(null, "member", "permanent", useBasicCache: true).Account);
        Assert.AreEqual(77u, db.UserHistorySettings.AsNoTracking().Single(s => s.UserId == "member").MaxSavedHistoryCount);
        Assert.AreEqual(reset, _accounts.List(_owner, Token).Single(u => !u.IsOwner));
        Assert.IsTrue(reset.PasswordChangeRequired);
        Login("member", temporaryPassword);
        AssertStatus(412, () => _accounts.ResetPassword(_owner, "member", revision, Token));
        var (next, nextPassword) = _accounts.ResetPassword(_owner, "member", reset.Revision, Token);
        Assert.IsNull(_credentials.Authenticate(null, "member", temporaryPassword).Account);
        Login("member", nextPassword);

        _credentials.EndWebSession(_owner.GetUserId(), _owner.FindFirstValue(ClaimTypes.Sid)!);
        AssertStatus(401, () => _accounts.ResetPassword(_owner, "member", next.Revision, Token));
        AssertStatus(401, () => _accounts.List(_owner, Token));
        AssertStatus(401, () => _accounts.Create(_owner, "third", Token));
    }
}
