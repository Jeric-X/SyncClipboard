using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Utilities;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Controllers;

internal static class UserManagementEndpoints
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record CreateRequest(string UserName);

    // Explicit opt-in for isolated hosts until multi-account login and resource cleanup ship together.
    public static void MapUserManagement(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var logger = app.Services.GetRequiredService<ILogger<UserManagementService>>();
        UserManagementService.ResumeDeletions(scope.ServiceProvider.GetRequiredService<ServerDbContext>(), logger);

        var requests = app.Services.GetRequiredService<UserRequestTracker>();
        var group = app.MapGroup("/api/admin/users").AddEndpointFilter(AuthorizeOwner);
        group.MapGet("", UserManagementService.ListAsync);
        group.MapPost("", Create);
        group.MapPost("/{id}/reset-password", (HttpContext http, string id) => Change(http, id, UserAction.ResetPassword));
        group.MapPost("/{id}/disable", (HttpContext http, string id) => Change(http, id, UserAction.Disable));
        group.MapPost("/{id}/enable", (HttpContext http, string id) => Change(http, id, UserAction.Enable));
        group.MapDelete("/{id}", (HttpContext http, string id) => Change(http, id, UserAction.Delete));

        UserManagementService Service(HttpContext http)
        {
            var services = http.RequestServices;
            return new UserManagementService(services.GetRequiredService<ServerDbContext>(),
                services.GetRequiredService<DatabaseCredentialChecker>());
        }

        async Task<IResult> Create(HttpContext http, CancellationToken token)
        {
            if (!http.Request.HasJsonContentType())
                return Error(400, "invalid_request");
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 4096;
            var request = await http.Request.ReadFromJsonAsync<CreateRequest>(token);
            if (!DatabaseCredentialChecker.ValidNewName(request?.UserName))
                return Error(400, "invalid_username");

            var (user, temporaryPassword) = Service(http).Apply(http.User, UserAction.Create, null, null, request.UserName, token);
            return Results.Json(new { user, temporaryPassword }, statusCode: 201);
        }

        IResult Change(HttpContext http, string id, UserAction action)
        {
            var match = http.Request.Headers.IfMatch.ToString();
            if (match.Length == 0)
                return Error(428, "revision_required");
            if (match.Length != 34 || match[0] != '"' || match[^1] != '"' || !Guid.TryParseExact(match[1..^1], "N", out _))
                return Error(400, "invalid_revision");

            var service = Service(http);
            var (user, temporaryPassword) = service.Apply(http.User, action, id, match[1..^1], null, http.RequestAborted);
            if (action == UserAction.Delete)
            {
                // The last cancelled handler can outlive this response. Never capture its caller's scoped database.
                requests.AfterRequestsDrain(id, () =>
                {
                    if (app.Lifetime.ApplicationStopping.IsCancellationRequested)
                        return;
                    using var cleanup = app.Services.CreateScope();
                    UserManagementService.CompleteDeletion(cleanup.ServiceProvider.GetRequiredService<ServerDbContext>(), id, logger);
                });
                return Results.Accepted();
            }
            return action == UserAction.ResetPassword ? Results.Ok(new { user, temporaryPassword }) : Results.NoContent();
        }
    }

    private static async ValueTask<object?> AuthorizeOwner(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var ticket = await http.AuthenticateAsync(WebAuthentication.Cookie);
        if (ticket.Principal is not { } actor)
            return Error(401, "unauthorized");
        var authorization = http.RequestServices.GetRequiredService<IAuthorizationService>();
        if (http.Request.Headers.ContainsKey("Authorization") || !actor.IsInRole(WebAuthentication.OwnerRole) ||
            !(await authorization.AuthorizeAsync(actor, http, WebAuthentication.Cookie)).Succeeded)
            return Error(403, "forbidden");

        http.User = actor;
        try
        {
            return await next(context);
        }
        catch (UserManagementException ex)
        {
            return Error(ex.Status, ex.Code);
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
        {
            return Error(400, "invalid_request");
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            return Error(500, "user_storage_error");
        }
    }

    private static IResult Error(int status, string code) => Results.Json(new { code }, statusCode: status);
}
