using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Log;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services.User;

internal sealed record UserSummary(string UserId, string UserName, bool IsOwner, UserState State,
    bool PasswordChangeRequired, string Revision);

public sealed class UserAccountService(
    IServiceScopeFactory scopes, DatabaseCredentialChecker credentials, ILogger<UserAccountService> logger)
{
    internal (UserSummary User, string TemporaryPassword) Create(ClaimsPrincipal actor, string? name, CancellationToken token)
    {
        var (account, temporaryPassword) = credentials.WithManager(actor, check =>
        {
            if (!UserNameValidator.IsValidNewName(name))
                throw new UserManagementException(400, "invalid_username");

            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var password = InitialCredentials.GeneratePassword();
            var hash = DatabaseCredentialChecker.HashInitialPassword(name, password);
            check();

            // Acquire SQLite's writer lock before checking either unique key.
            using var transaction = db.Database.BeginTransaction();
            if (db.Users.Any(u => u.UserName == name))
                throw new UserManagementException(409, "username_taken");

            var occupied = db.Users.Select(u => u.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var id = AllocateId(name, occupied, token);
            var user = new UserEntity
            {
                UserId = id,
                UserName = name,
                PasswordHash = hash,
                PasswordChangeRequired = true
            };
            db.Users.Add(user);
            db.UserHistorySettings.Add(new() { UserId = id });
            db.UserStorageQuotas.Add(new() { UserId = id, UsedBytes = 0 });
            db.SaveChanges();
            check();
            transaction.Commit();
            return (credentials.AddAccount(user, created: true), password);
        }, token);

        logger.LogOperation(actor.GetUserId(), account.UserId, "create_user", "success");
        return (account, temporaryPassword);
    }

    private static string AllocateId(string name, HashSet<string> occupied, CancellationToken token)
    {
        var prefix = new string(name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray()).ToLowerInvariant();
        // Exhaust each suffix length in random order before extending the ID.
        for (var length = prefix.Length == 0 ? 6 : prefix.Length; length <= 255; length++)
        {
            if (FindAvailable(prefix, length) is { } id)
                return id;
        }
        throw new UserManagementException(503, "user_id_unavailable");

        string? FindAvailable(string candidate, int length)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.Length == length)
                return occupied.Contains(candidate) || FileSys.SafeFileName(candidate) != candidate ? null : candidate;

            var choices = "abcdefghijklmnopqrstuvwxyz0123456789-_".ToCharArray();
            Random.Shared.Shuffle(choices);
            foreach (var c in choices)
            {
                if (FindAvailable(candidate + c, length) is { } available)
                    return available;
            }
            return null;
        }
    }

    internal UserSummary[] List(ClaimsPrincipal actor, CancellationToken token) =>
        credentials.WithManager(actor, check =>
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var result = new List<UserSummary>();
            foreach (var user in db.Users.AsNoTracking().OrderBy(u => u.UserName))
            {
                token.ThrowIfCancellationRequested();
                if (credentials.GetSummary(user) is { } summary)
                    result.Add(summary);
            }
            check();
            return result.ToArray();
        }, token);

    // A request with a pre-restart revision must fail as stale even before the first list request.
    internal void EnsureTarget(ClaimsPrincipal actor, string id, CancellationToken token)
    {
        credentials.WithManager(actor, _ =>
        {
            if (credentials.GetAccountVersion(id) is not null)
                return null;

            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var user = db.Users.AsNoTracking().SingleOrDefault(u => u.UserId == id);
            return user is null ? null : credentials.GetSummary(user);
        }, token);
    }

    internal (UserSummary User, string TemporaryPassword) ResetPassword(ClaimsPrincipal actor, string id,
        string revision, CancellationToken token)
    {
        EnsureTarget(actor, id, token);
        var password = InitialCredentials.GeneratePassword();
        return (credentials.ResetPassword(actor, id, revision, password, Save, token), password);

        void Save(string hash, Action check)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            using var transaction = db.Database.BeginTransaction();
            var count = db.Users.Where(u => u.UserId == id && u.Role == UserRole.User && u.State == UserState.Enabled)
                .ExecuteUpdate(setters => setters
                    .SetProperty(u => u.PasswordHash, hash)
                    .SetProperty(u => u.PasswordChangeRequired, true)
                    .SetProperty(u => u.AllowSyncBeforePasswordChange, false));
            if (count != 1)
                throw new UserManagementException(409, "invalid_user_state");

            check();
            transaction.Commit();
        }
    }
}
