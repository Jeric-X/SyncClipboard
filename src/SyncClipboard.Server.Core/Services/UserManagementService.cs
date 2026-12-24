using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Services;

internal sealed record UserSummary(string UserId, string UserName, bool IsOwner, string State,
    bool PasswordChangeRequired, string Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DeletionFailed)
{
    public static UserSummary From(UserEntity user) =>
        new(user.UserId, user.UserName, user.Role == UserRole.Owner, user.State.ToString().ToLowerInvariant(),
            user.PasswordChangeRequired, user.Revision, user.State == UserState.Deleting ? user.DeletionFailed : null);
}

internal enum UserAction { Create, ResetPassword, Disable, Enable, Delete }

internal sealed class UserManagementException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed class UserManagementService(ServerDbContext db, DatabaseCredentialChecker credentials)
{
    public static Task<UserSummary[]> ListAsync(ServerDbContext db, CancellationToken token) =>
        db.Users.OrderBy(user => user.UserName)
            .Select(user => new UserSummary(user.UserId, user.UserName, user.Role == UserRole.Owner,
                user.State.ToString().ToLowerInvariant(), user.PasswordChangeRequired, user.Revision,
                user.State == UserState.Deleting ? user.DeletionFailed : null))
            .ToArrayAsync(token);

    public (UserSummary User, string? TemporaryPassword) Apply(ClaimsPrincipal actor, UserAction action,
        string? id, string? revision, string? name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var password = action is UserAction.Create or UserAction.ResetPassword ? InitialCredentials.GeneratePassword() : null;
        var hash = action == UserAction.Create ? DatabaseCredentialChecker.HashInitialPassword(name, password) : null;
        var updated = credentials.CommitManagementChange(actor.GetUserId(),
            actor.FindFirstValue(WebAuthentication.CredentialVersionClaim), actor.FindFirstValue(ClaimTypes.Sid),
            id, Save, token) ?? throw new UserManagementException(401, "unauthorized");

        return (UserSummary.From(updated), password);

        UserEntity Save(Func<bool> hasSession)
        {
            token.ThrowIfCancellationRequested();
            // SQLite takes the writer lock before either uniqueness check or the version check.
            using var transaction = db.Database.BeginTransaction();
            var user = action == UserAction.Create ? Create(name!, hash!, token) : Change(id!, revision!, action, password);
            token.ThrowIfCancellationRequested();
            db.SaveChanges();
            token.ThrowIfCancellationRequested();
            if (!hasSession())
                throw new UserManagementException(401, "unauthorized");
            transaction.Commit();
            return user;
        }
    }

    private UserEntity Create(string name, string hash, CancellationToken token)
    {
        if (db.Users.Any(user => user.UserName == name))
            throw new UserManagementException(409, "username_taken");

        var id = AllocateId(name, token);
        var user = new UserEntity
        {
            UserId = id,
            UserName = name,
            PasswordHash = hash,
            PasswordChangeRequired = true,
            Role = UserRole.User
        };
        db.Users.Add(user);
        db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = id });
        return user;
    }

    private string AllocateId(string name, CancellationToken token)
    {
        var prefix = new string(name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray()).ToLowerInvariant();
        var occupied = db.Users.Select(user => user.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Visit each suffix of a given length at most once before adding another character.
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

    private UserEntity Change(string id, string revision, UserAction action, string? password)
    {
        var user = db.Users.SingleOrDefault(row => row.UserId == id) ?? throw new UserManagementException(404, "user_not_found");
        if (user.Role != UserRole.User)
            throw new UserManagementException(403, "owner_protected");
        if (user.Revision != revision)
            throw new UserManagementException(412, "stale_revision");

        switch (action, user.State)
        {
            case (UserAction.ResetPassword, UserState.Enabled):
                user.PasswordHash = DatabaseCredentialChecker.HashInitialPassword(user.UserName, password);
                user.PasswordChangeRequired = true;
                user.AllowSyncBeforePasswordChange = false;
                break;
            case (UserAction.Disable, UserState.Enabled):
                user.State = UserState.Disabled;
                break;
            case (UserAction.Enable, UserState.Disabled):
                user.State = UserState.Enabled;
                break;
            case (UserAction.Delete, UserState.Disabled):
                user.State = UserState.Deleting;
                break;
            case (UserAction.Delete, UserState.Deleting):
                return user;
            default:
                throw new UserManagementException(409, "invalid_user_state");
        }
        user.Revision = Guid.NewGuid().ToString("N");
        return user;
    }

    public static void ResumeDeletions(ServerDbContext db, ILogger logger)
    {
        var pending = db.Users.Where(user => user.Role == UserRole.User && user.State == UserState.Deleting)
            .Select(user => user.UserId).ToArray();
        foreach (var id in pending)
            CompleteDeletion(db, id, logger);
    }

    public static void CompleteDeletion(ServerDbContext db, string id, ILogger logger)
    {
        var pending = db.Users.Where(user => user.UserId == id && user.Role == UserRole.User && user.State == UserState.Deleting);
        try
        {
            using var transaction = db.Database.BeginTransaction();
            if (!pending.Any())
                return;

            db.HistoryRecords.Where(row => row.UserId == id).ExecuteDelete();
            db.UserHistorySettings.Where(row => row.UserId == id).ExecuteDelete();
            pending.ExecuteDelete();
            transaction.Commit();
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogError("Failed to delete account {UserId}. Cleanup will be retried at startup.", id);
            var revision = Guid.NewGuid().ToString("N");
            pending.Where(user => !user.DeletionFailed).ExecuteUpdate(setters => setters
                .SetProperty(user => user.DeletionFailed, true)
                .SetProperty(user => user.Revision, revision));
        }
    }
}
