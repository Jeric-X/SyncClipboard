using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Data.Common;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services;

internal sealed class UserRequestTracker : IMiddleware
{
    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }

        var lifetimes = http.RequestServices.GetRequiredService<DatabaseCredentialChecker>().Lifetimes;
        var id = http.User.GetUserId();
        var version = http.User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
        using var request = lifetimes.TryTrackRequest(id, version, out var disabled, out var deleted);
        if (request is null || disabled.IsCancellationRequested)
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // Credential edits survive their own credential change, but never a disable.
        using var registration = http.GetEndpoint()?.Metadata.GetMetadata<ChangesCredentialsAttribute>() is not null
            ? disabled.Register(http.Abort) : default;
        using var lifetime = deleted.Register(http.Abort);

        // A user data route can belong to someone other than the caller. Bind both
        // lifetimes before MVC reads any request body, including a slow upload.
        if (http.Request.RouteValues["userId"] is not string targetId || targetId == id)
        {
            await next(http);
            return;
        }

        await InvokeForTargetAsync(lifetimes, http, targetId, next);
    }

    private static async Task InvokeForTargetAsync(UserLifetimeRegistry lifetimes, HttpContext http, string targetId,
        RequestDelegate next)
    {
        http.Response.Headers.CacheControl = "no-store";
        using var target = lifetimes.TryTrack(targetId, out var targetDeleted);
        if (target is null)
        {
            http.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        using var targetLifetime = targetDeleted.Register(http.Abort);
        UserState? state;
        try
        {
            var db = http.RequestServices.GetRequiredService<ServerDbContext>();
            state = await db.GetUserStateAsync(targetId, http.RequestAborted);
        }
        catch (DbException)
        {
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?> { ["code"] = "storage_unavailable" }).ExecuteAsync(http);
            return;
        }

        if (state is null or UserState.Deleting)
        {
            http.Response.StatusCode = state is null ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict;
            return;
        }

        await next(http);
    }
}
