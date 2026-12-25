using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services.User;

internal sealed class UserManagementException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed class UserStateService(
    IServiceScopeFactory scopes, DatabaseCredentialChecker credentials, UserDeletionService deletions)
{
    public string ChangeState(ClaimsPrincipal actor, string id, string revision, UserState state, CancellationToken token)
    {
        var updated = credentials.ChangeAccountState(actor.GetUserId(),
            actor.FindFirstValue(WebAuthentication.CredentialVersionClaim), actor.FindFirstValue(ClaimTypes.Sid),
            id, revision, state, Save, token);
        if (state == UserState.Deleting)
            _ = deletions.ScheduleAsync(id, updated);
        return updated;

        void Save(UserState previous, Func<bool> hasSession)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            using var transaction = db.Database.BeginTransaction();
            var count = db.Users.Where(u => u.UserId == id && u.Role == UserRole.User && u.State == previous)
                .ExecuteUpdate(setters => setters.SetProperty(u => u.State, state));
            if (count != 1)
                throw new UserManagementException(409, "invalid_user_state");

            token.ThrowIfCancellationRequested();
            if (!hasSession())
                throw new UserManagementException(401, "unauthorized");
            transaction.Commit();
        }
    }
}
