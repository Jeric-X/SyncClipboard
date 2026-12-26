using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services.User;

internal sealed class UserDeletionService(
    IServiceScopeFactory scopes, DatabaseCredentialChecker credentials, AuthenticationFailureLimiter limiter,
    ServerEnvProvider env, CurrentClipboardStore clipboard, PendingUploadStore uploads,
    IHostApplicationLifetime lifetime, ILogger<UserDeletionService> logger, ILogger<ManagementAudit> auditLogger) : IHostedService
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task> _jobs = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        var pending = db.Users.AsNoTracking().Where(u => u.Role == UserRole.User &&
            (u.State == UserState.Deleting || u.State == UserState.DeletionFailed)).ToList();
        foreach (var user in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                user.State = UserState.Deleting;
                credentials.AddAccount(user);
                _ = ScheduleAsync(user.UserId, credentials.GetAccountVersion(user.UserId)!);
            }
            catch (Exception ex)
            {
                AuditCleanup(user.UserId, "failed", "resume_failed");
                logger.LogError(ex, "Cannot resume deletion for account {UserId}.", user.UserId);
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
            return Task.WhenAll(_jobs.Values).WaitAsync(cancellationToken);
    }

    internal Task ScheduleAsync(string id, string revision)
    {
        var stopping = lifetime.ApplicationStopping;
        lock (_gate)
        {
            if (_jobs.TryGetValue(revision, out var running))
                return running;

            // A delayed duplicate must never cancel work for a replacement account.
            var operations = credentials.GetDeletion(id, revision);
            if (operations is null || stopping.IsCancellationRequested)
                return Task.CompletedTask;

            var drained = operations.StopAsync();
            var job = Task.Run(async () =>
            {
                try
                {
                    await drained.WaitAsync(stopping);
                    stopping.ThrowIfCancellationRequested();
                    Delete(id);
                    credentials.FinishDeletion(id, revision, failed: false);
                    AuditCleanup(id, "success", "ok");
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    AuditCleanup(id, "failed", "shutdown");
                }
                catch (Exception ex)
                {
                    AuditCleanup(id, "failed", "cleanup_failed");
                    logger.LogError(ex, "Cannot delete account {UserId}. Will retry at startup.", id);
                    MarkFailed(id, revision);
                }
                finally
                {
                    lock (_gate)
                        _jobs.Remove(revision);
                }
            });
            _jobs.Add(revision, job);
            return job;
        }
    }

    private void AuditCleanup(string id, string result, string reason)
    {
        using var audit = new ManagementAudit(auditLogger, "delete_cleanup", "@system") { TargetId = id };
        audit.Finish(result, reason);
    }

    private static IQueryable<UserEntity> Pending(ServerDbContext db, string id) =>
        db.Users.Where(u => u.UserId == id && u.Role == UserRole.User &&
            (u.State == UserState.Deleting || u.State == UserState.DeletionFailed));

    private void Delete(string id)
    {
        var directory = env.GetUserDir(id);
        clipboard.Forget(id);
        uploads.Forget(id);
        HistoryService.ForgetDirectory(directory);
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (DirectoryNotFoundException) when (!File.Exists(directory) && !Directory.Exists(directory)) { }

        // Release the ID, name and charged usage together, only after all files are gone.
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        using var transaction = db.Database.BeginTransaction();
        db.HistoryRecords.Where(r => r.UserId == id).ExecuteDelete();
        db.UserHistorySettings.Where(s => s.UserId == id).ExecuteDelete();
        db.UserStorageQuotas.Where(q => q.UserId == id).ExecuteDelete();
        if (Pending(db, id).ExecuteDelete() != 1)
            throw new DbUpdateConcurrencyException();
        limiter.ClearAfterPasswordChange(id);
        transaction.Commit();
    }

    private void MarkFailed(string id, string revision)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            // A partial directory deletion may already have freed some capacity.
            try
            {
                var history = scope.ServiceProvider.GetRequiredService<HistoryService>();
                if (history.MeasureHistoryFileBytes(id, CancellationToken.None) is { } bytes)
                    db.UserStorageQuotas.Where(q => q.UserId == id).ExecuteUpdate(s => s.SetProperty(q => q.UsedBytes, bytes));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not reconcile storage for account {UserId}.", id);
            }

            if (Pending(db, id).ExecuteUpdate(s => s.SetProperty(u => u.State, UserState.DeletionFailed)) == 1)
                credentials.FinishDeletion(id, revision, failed: true);
        }
        catch (Exception ex)
        {
            // The original deleting state alone is sufficient for recovery.
            logger.LogError(ex, "Could not persist cleanup failure for account {UserId}.", id);
        }
    }
}
