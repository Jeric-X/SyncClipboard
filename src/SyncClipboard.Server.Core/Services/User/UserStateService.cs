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

public sealed class UserStateService(
    IServiceScopeFactory scopes, DatabaseCredentialChecker credentials, UserDeletionService deletions,
    UserAccountService accounts)
{
    internal string ChangeState(ClaimsPrincipal actor, string id, string revision, UserState state, CancellationToken token)
    {
        accounts.EnsureTarget(actor, id, token);
        var updated = credentials.ChangeAccountState(actor, id, revision, state, Save, token);
        if (state == UserState.Deleting)
            _ = deletions.ScheduleAsync(id, updated);
        return updated;

        void Save(UserState previous, Action check)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            using var transaction = db.Database.BeginTransaction();
            var count = db.Users.Where(u => u.UserId == id && u.Role == UserRole.User && u.State == previous)
                .ExecuteUpdate(setters => setters.SetProperty(u => u.State, state));
            if (count != 1)
                throw new UserManagementException(409, "invalid_user_state");

            check();
            transaction.Commit();
        }
    }
}
