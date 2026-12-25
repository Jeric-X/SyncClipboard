using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services;

internal sealed class UserManagementException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed class UserDeletionService(
    IServiceScopeFactory scopes, DatabaseCredentialChecker credentials, UserLifetimeRegistry lifetimes,
    ServerEnvProvider env, CurrentClipboardStore clipboard, PendingUploadStore uploads,
    IHostApplicationLifetime lifetime, ILogger<UserDeletionService> logger) : IHostedService
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Id, string Revision), Task> _jobs = [];

    public UserEntity ChangeState(ClaimsPrincipal actor, string id, string revision, UserState state, CancellationToken token)
    {
        var updated = credentials.CommitManagementChange(actor.GetUserId(),
            actor.FindFirstValue(WebAuthentication.CredentialVersionClaim), actor.FindFirstValue(ClaimTypes.Sid),
            id, Save, token) ?? throw new UserManagementException(401, "unauthorized");
        if (updated.State == UserState.Deleting)
            _ = ScheduleAsync(id, updated.Revision);
        return updated;

        UserEntity Save(Func<bool> hasSession)
        {
            token.ThrowIfCancellationRequested();
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            using var transaction = db.Database.BeginTransaction();
            var user = db.Users.SingleOrDefault(row => row.UserId == id)
                ?? throw new UserManagementException(404, "user_not_found");
            if (user.Role != UserRole.User)
                throw new UserManagementException(403, "owner_protected");
            if (user.Revision != revision)
                throw new UserManagementException(412, "stale_revision");

            if ((user.State, state) is (UserState.Enabled, UserState.Disabled)
                or (UserState.Disabled, UserState.Enabled or UserState.Deleting))
            {
                user.State = state;
                user.Revision = Guid.NewGuid().ToString("N");
                db.SaveChanges();
            }
            else if (state != UserState.Deleting || user.State != UserState.Deleting)
            {
                throw new UserManagementException(409, "invalid_user_state");
            }

            token.ThrowIfCancellationRequested();
            if (!hasSession())
                throw new UserManagementException(401, "unauthorized");
            transaction.Commit();
            return user;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        var pending = db.Users.Where(u => u.Role == UserRole.User && u.State == UserState.Deleting)
            .Select(u => new { u.UserId, u.Revision }).ToArray();
        foreach (var user in pending)
            _ = ScheduleAsync(user.UserId, user.Revision);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
            return Task.WhenAll(_jobs.Values).WaitAsync(cancellationToken);
    }

    internal Task ScheduleAsync(string id, string revision)
    {
        var key = (id, revision);
        var stopping = lifetime.ApplicationStopping;
        lock (_gate)
        {
            if (_jobs.TryGetValue(key, out var running))
                return running;
            if (stopping.IsCancellationRequested)
                return Task.CompletedTask;

            // Never run synchronous SQLite or directory work on the management request.
            var job = Task.Run(async () =>
            {
                try
                {
                    await DeleteAsync(id, revision, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                catch (Exception)
                {
                    logger.LogError("Could not delete account {UserId}. Cleanup will be retried at startup.", id);
                    MarkFailed(id, revision);
                }
                finally
                {
                    lock (_gate)
                        _jobs.Remove(key);
                }
            });
            _jobs.Add(key, job);
            return job;
        }
    }

    private static IQueryable<UserEntity> Pending(ServerDbContext db, string id, string revision) =>
        db.Users.Where(u => u.UserId == id && u.Role == UserRole.User && u.State == UserState.Deleting && u.Revision == revision);

    private async Task DeleteAsync(string id, string revision, CancellationToken stopping)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        var pending = Pending(db, id, revision);
        // A delayed duplicate must not close the replacement account's admission gate.
        if (!await pending.AnyAsync(stopping))
            return;

        using var closure = lifetimes.Close(id, out var drained);
        await drained.WaitAsync(stopping);
        if (!await pending.AnyAsync(stopping))
            return;

        var directory = env.GetUserDir(id);
        HistoryService.ForgetDirectory(directory);
        clipboard.Forget(id);
        uploads.Forget(id);
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (DirectoryNotFoundException) when (!File.Exists(directory) && !Directory.Exists(directory)) { }

        // Keep the name, ID and charged usage until all files have gone. Never hold
        // the SQLite writer lock while waiting for requests or deleting files.
        using var transaction = db.Database.BeginTransaction();
        db.HistoryRecords.Where(r => r.UserId == id).ExecuteDelete();
        db.UserHistorySettings.Where(s => s.UserId == id).ExecuteDelete();
        db.UserStorageQuotas.Where(q => q.UserId == id).ExecuteDelete();
        if (pending.ExecuteDelete() != 1)
            throw new DbUpdateConcurrencyException();
        credentials.ForgetLoginFailures(id);
        transaction.Commit();
    }

    private void MarkFailed(string id, string revision)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var pending = Pending(db, id, revision);
            if (!pending.Any())
                return;

            // A partial recursive delete may already have freed some capacity.
            try
            {
                var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
                if (history.MeasureHistoryFileBytes(id, CancellationToken.None) is { } bytes)
                    db.UserStorageQuotas.Where(q => q.UserId == id).ExecuteUpdate(s => s.SetProperty(q => q.UsedBytes, bytes));
            }
            catch (Exception)
            {
                logger.LogError("Could not reconcile storage for account {UserId}.", id);
            }

            var next = Guid.NewGuid().ToString("N");
            pending.Where(u => !u.DeletionFailed).ExecuteUpdate(s => s
                .SetProperty(u => u.DeletionFailed, true).SetProperty(u => u.Revision, next));
        }
        catch (Exception)
        {
            // The original deleting state alone is sufficient for recovery.
            logger.LogError("Could not persist cleanup failure for account {UserId}.", id);
        }
    }
}
