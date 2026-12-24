using SyncClipboard.Server.Core.CredentialChecker;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services;

internal sealed class UserRequestTracker : IMiddleware
{
    private sealed class Requests
    {
        public int Count;
        public Action? WhenDrained;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Requests> _requests = new(StringComparer.Ordinal);

    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }

        var credentials = http.RequestServices.GetRequiredService<DatabaseCredentialChecker>();
        var id = http.User.GetUserId();
        var version = http.User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
        Requests requests;
        CancellationToken disabled;
        lock (_gate)
        {
            // Recheck while registering so deletion cannot miss an already authenticated request.
            disabled = credentials.GetAccountDisabled(id, version);
            if (disabled.IsCancellationRequested)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (!_requests.TryGetValue(id, out requests!))
                _requests.Add(id, requests = new Requests());
            requests.Count++;
        }

        try
        {
            // Disable also cancels credential edits, which normally survive their own version change.
            using var registration = http.GetEndpoint()?.Metadata.GetMetadata<ChangesCredentialsAttribute>() is not null
                ? disabled.Register(http.Abort) : default;
            await next(http);
        }
        finally
        {
            Action? cleanup = null;
            lock (_gate)
            {
                if (--requests.Count == 0)
                {
                    _requests.Remove(id);
                    cleanup = requests.WhenDrained;
                }
            }
            cleanup?.Invoke();
        }
    }

    internal void AfterRequestsDrain(string userId, Action cleanup)
    {
        lock (_gate)
        {
            if (_requests.TryGetValue(userId, out var requests))
            {
                requests.WhenDrained ??= cleanup;
                return;
            }
        }
        cleanup();
    }
}
