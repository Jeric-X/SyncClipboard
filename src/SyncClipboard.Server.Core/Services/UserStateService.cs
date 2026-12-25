using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services;

internal sealed class UserManagementException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed class UserStateService(IServiceScopeFactory scopes, DatabaseCredentialChecker credentials)
{
    public UserEntity ChangeState(ClaimsPrincipal actor, string id, string revision, UserState state, CancellationToken token)
    {
        return credentials.CommitManagementChange(actor.GetUserId(),
            actor.FindFirstValue(WebAuthentication.CredentialVersionClaim), actor.FindFirstValue(ClaimTypes.Sid),
            id, Save, token) ?? throw new UserManagementException(401, "unauthorized");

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

            if ((user.State, state) is not ((UserState.Enabled, UserState.Disabled) or (UserState.Disabled, UserState.Enabled)))
                throw new UserManagementException(409, "invalid_user_state");

            user.State = state;
            user.Revision = Guid.NewGuid().ToString("N");
            db.SaveChanges();
            token.ThrowIfCancellationRequested();
            if (!hasSession())
                throw new UserManagementException(401, "unauthorized");
            transaction.Commit();
            return user;
        }
    }
}
