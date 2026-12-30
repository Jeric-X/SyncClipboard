using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;
using System.Data.Common;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Services.User;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class TrackTargetUserAttribute(string routeParameter) : Attribute
{
    internal static string? GetTargetId(HttpContext http)
    {
        var tracking = http.GetEndpoint()?.Metadata.GetMetadata<TrackTargetUserAttribute>();
        return tracking?.Resolve(http.Request.RouteValues);
    }

    private string Resolve(RouteValueDictionary values) => values[routeParameter] as string
        ?? throw new InvalidOperationException($"Missing target user route parameter '{routeParameter}'.");
}

// One per account, shared across credential changes. A reused ID gets a new instance.
internal sealed class UserOperations
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _deleting = new();
    private readonly EncryptionGate _encryption = new();
    private int _active;
    private TaskCompletionSource? _drained;

    private ScopeGuard? Enter()
    {
        lock (_gate)
        {
            if (_deleting.IsCancellationRequested)
                return null;
            _active++;
        }
        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                if (--_active == 0)
                    _drained?.TrySetResult();
            }
        });
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            var cancelled = _deleting.CancelAsync();
            if (_active == 0)
                return cancelled;

            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Task.WhenAll(cancelled, _drained.Task);
        }
    }

    internal static async Task TrackRequestAsync(HttpContext http, RequestDelegate next)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }

        var credentials = http.RequestServices.GetRequiredService<DatabaseCredentialChecker>();
        var id = http.User.GetUserId();
        var revision = http.User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
        var operations = revision is null ? null : credentials.GetOperations(id, revision);
        using var request = operations?.Enter();
        if (request is null)
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        http.Features.Set(operations!._encryption);

        // Owner quota requests also hold the target, starting before MVC reads the body.
        if (TrackTargetUserAttribute.GetTargetId(http) is string targetId && id != targetId)
            await TrackTargetRequestAsync(http, next, credentials, targetId);
        else
            await next(http);
    }

    private static async Task TrackTargetRequestAsync(HttpContext http, RequestDelegate next,
        DatabaseCredentialChecker credentials, string targetId)
    {
        http.Response.Headers.CacheControl = "no-store";
        UserOperations? target;
        try
        {
            var db = http.RequestServices.GetRequiredService<ServerDbContext>();
            target = await credentials.GetTargetAsync(db, targetId, http.RequestAborted);
        }
        catch (DbException)
        {
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?> { ["code"] = "storage_unavailable" }).ExecuteAsync(http);
            return;
        }

        if (target is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var operation = target.Enter();
        if (operation is null)
        {
            http.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        using var cancellation = target._deleting.Token.Register(http.Abort);
        await next(http);
    }

    internal static async Task RunBackgroundAsync(IServiceProvider services, string id, Func<CancellationToken, Task> run,
        CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        var credentials = services.GetService<DatabaseCredentialChecker>();
        if (credentials is null)
        {
            await run(stopping);
            return;
        }

        var db = services.GetRequiredService<ServerDbContext>();
        var account = await credentials.GetTargetAsync(db, id, stopping);
        if (account is null)
            return;
        using var operation = account.Enter();
        if (operation is null)
            return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, account._deleting.Token);
        try
        {
            await run(linked.Token);
        }
        catch (OperationCanceledException) when (account._deleting.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            // Continue with the next account.
        }
    }
}
