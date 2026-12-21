using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.CredentialChecker;
using System.Security.Claims;

namespace SyncClipboard.Server.Core;

public static class PasswordEndpoints
{
    private sealed class PasswordChangeRequest
    {
        public string? CurrentPassword { get; init; }
        public string? NewPassword { get; init; }
    }

    public static void MapPasswordChange(this WebApplication app, FileCredentialChecker credentials)
    {
        app.MapPost("/api/password", (ClaimsPrincipal user, PasswordChangeRequest request) =>
        {
            if (request.CurrentPassword is null || request.NewPassword is null)
                return Results.BadRequest();

            try
            {
                return credentials.ChangePassword(user.FindFirstValue(ClaimTypes.Sid), request.CurrentPassword, request.NewPassword)
                    ? Results.NoContent()
                    : Results.Unauthorized();
            }
            catch (ArgumentException)
            {
                return Results.BadRequest();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                app.Logger.LogError(ex, "Failed to save the new server password.");
                return Results.Problem("Unable to update the server credentials.");
            }
        }).RequireAuthorization().WithMetadata(new RequestSizeLimitAttribute(256 * 1024));
    }
}
