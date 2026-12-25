using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Shared.Utilities;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services;

public sealed class UserRequestTracker : IMiddleware
{
    private sealed class Activity
    {
        public int Count;
        public TaskCompletionSource? Drained;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Activity> _active = new(StringComparer.Ordinal);

    // Always register before checking credentials or reading the account state. A new
    // operation after the drain must observe revocation or the committed deletion.
    internal ScopeGuard Track(string userId)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(userId, out var activity))
                _active.Add(userId, activity = new Activity());
            activity.Count++;
        }

        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                var activity = _active[userId];
                if (--activity.Count == 0)
                {
                    _active.Remove(userId);
                    activity.Drained?.TrySetResult();
                }
            }
        });
    }

    internal Task WaitAsync(string userId, CancellationToken token)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(userId, out var activity))
                return Task.CompletedTask;

            activity.Drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return activity.Drained.Task.WaitAsync(token);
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
        using var request = Track(id);
        var version = http.User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
        var disabled = credentials.GetAccountDisabled(id, version);
        if (disabled.IsCancellationRequested)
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
