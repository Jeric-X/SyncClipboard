using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Shared.Utilities;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services;

public sealed class UserRequestTracker : IMiddleware
{
    private sealed class Activity
    {
        public int Count;
        public int Closures;
        public TaskCompletionSource? Drained;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Activity> _active = new(StringComparer.Ordinal);

    private Activity GetActivity(string userId)
    {
        if (!_active.TryGetValue(userId, out var activity))
            _active.Add(userId, activity = new Activity());
        return activity;
    }

    internal ScopeGuard? TryTrack(string userId)
    {
        Activity activity;
        lock (_gate)
        {
            activity = GetActivity(userId);
            if (activity.Closures != 0)
                return null;

            activity.Count++;
        }

        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                if (--activity.Count != 0)
                    return;

                if (activity.Closures == 0)
                    _active.Remove(userId);
                else
                    activity.Drained?.TrySetResult();
            }
        });
    }

    // Close admission and observe outstanding work atomically. Keep the ID closed
    // through file removal and commit, even if there was nothing to wait for.
    internal ScopeGuard Close(string userId, out Task drained)
    {
        Activity activity;
        lock (_gate)
        {
            activity = GetActivity(userId);
            activity.Closures++;
            if (activity.Count == 0)
                drained = Task.CompletedTask;
            else
                drained = (activity.Drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                // A retry with a new revision can overlap the previous job's exit.
                if (--activity.Closures == 0 && activity.Count == 0)
                    _active.Remove(userId);
            }
        });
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
        using var request = TryTrack(id);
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
        await next(http);
    }
}
