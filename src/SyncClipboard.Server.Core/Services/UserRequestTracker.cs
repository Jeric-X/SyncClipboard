using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;
using System.Data.Common;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services;

public sealed class UserRequestTracker : IMiddleware
{
    // Overlapping operations share a lifetime even when the account is disabled.
    // Once all references are gone the ID can acquire a fresh, independent version.
    private sealed class UserVersion
    {
        public readonly CancellationTokenSource Deleted = new();
        public int Count;
        public int Closures;
        public TaskCompletionSource? Drained;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, UserVersion> _versions = new(StringComparer.Ordinal);

    private void Release(string userId, UserVersion version)
    {
        if (version.Count != 0)
            return;

        version.Drained?.TrySetResult();
        if (version.Closures == 0)
        {
            _versions.Remove(userId);
            version.Deleted.Dispose();
        }
    }

    private UserVersion GetUserVersion(string userId)
    {
        if (!_versions.TryGetValue(userId, out var version))
            _versions.Add(userId, version = new UserVersion());
        return version;
    }

    internal ScopeGuard? TryTrack(string userId, out CancellationToken deleted)
    {
        UserVersion version;
        lock (_gate)
        {
            version = GetUserVersion(userId);
            deleted = version.Deleted.Token;
            if (deleted.IsCancellationRequested)
                return null;

            version.Count++;
        }

        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                version.Count--;
                Release(userId, version);
            }
        });
    }

    // Close admission and observe outstanding work atomically. Keep the ID closed
    // through file removal and commit, even if there was nothing to wait for.
    internal ScopeGuard Close(string userId, out Task drained)
    {
        UserVersion version;
        lock (_gate)
        {
            version = GetUserVersion(userId);
            version.Closures++;
            var cancellation = version.Deleted.CancelAsync();
            drained = version.Count == 0 ? cancellation : Task.WhenAll(cancellation,
                (version.Drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task);
        }

        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                // A retry with a new revision can overlap the previous job's exit.
                version.Closures--;
                Release(userId, version);
            }
        });
    }

    internal async Task RunBackgroundAsync(string userId, Func<CancellationToken, Task> action, CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        using var work = TryTrack(userId, out var deleted);
        if (work is null)
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, deleted);
        try
        {
            await action(linked.Token);
        }
        catch (OperationCanceledException) when (deleted.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            // The caller can continue cleaning other accounts.
        }
    }

    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }

        var credentials = http.RequestServices.GetRequiredService<DatabaseCredentialChecker>();
        var id = http.User.GetUserId();
        using var request = TryTrack(id, out var deleted);
        var version = http.User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
        var disabled = credentials.GetAccountDisabled(id, version);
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

        await InvokeForTargetAsync(http, targetId, next);
    }

    private async Task InvokeForTargetAsync(HttpContext http, string targetId, RequestDelegate next)
    {
        http.Response.Headers.CacheControl = "no-store";
        using var target = TryTrack(targetId, out var targetDeleted);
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
