using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Log;
using SyncClipboard.Server.Core.Swagger;
using SyncClipboard.Server.Core.Utilities;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[Tags(ApiTags.Credentials)]
[Route("api/credentials")]
[Consumes("application/json")]
[RequestSizeLimit(256 * 1024)]
public class CredentialsController(DatabaseCredentialChecker credentials, ServerDbContext db,
    ILogger<CredentialsController> logger) : ControllerBase
{
    public sealed class PasswordChangeRequest
    {
        [SkipRequestLogging]
        public required string CurrentPassword { get; init; }
        [SkipRequestLogging]
        public required string NewPassword { get; init; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class UserNameChangeRequest
    {
        [SkipRequestLogging]
        public required string UserName { get; init; }
    }

    [Authorize(Policy = WebAuthentication.Cookie)]
    [ChangesCredentials]
    [HttpPut("username")]
    public Task<IActionResult> ChangeUserName(UserNameChangeRequest request, CancellationToken token) =>
        SaveChange((version, session) =>
            (credentials.ChangeUserName(db, User.GetUserId(), version, session, request.UserName, token), TimeSpan.Zero));

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class InitialCredentialsRequest
    {
        [SkipRequestLogging]
        public required string UserName { get; init; }
        [SkipRequestLogging]
        public required string NewPassword { get; init; }
    }

    [Authorize(Policy = WebAuthentication.Session)]
    [ChangesCredentials]
    [HttpPut("initial")]
    public Task<IActionResult> SetInitialCredentials(InitialCredentialsRequest request, CancellationToken token) =>
        SaveChange((version, session) => credentials.SetInitialCredentials(db, User.GetUserId(), version, session,
            AuthenticationSource.GetIpAddress(HttpContext), request.UserName, request.NewPassword, token));

    [Authorize(Policy = WebAuthentication.Cookie)]
    [ChangesCredentials]
    [HttpPut("password")]
    public Task<IActionResult> ChangePassword(PasswordChangeRequest request, CancellationToken token) =>
        SaveChange((version, session) => credentials.ChangePassword(db, User.GetUserId(), version, session,
            AuthenticationSource.GetIpAddress(HttpContext), request.CurrentPassword, request.NewPassword, token));

    private async Task<IActionResult> SaveChange(
        Func<string?, string?, (CredentialChangeResult Result, TimeSpan RetryAfter)> change)
    {
        try
        {
            var versionId = User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
            var webSessionId = User.FindFirstValue(ClaimTypes.Sid);
            var (result, retryAfter) = change(versionId, webSessionId);
            if (retryAfter > TimeSpan.Zero)
            {
                Web.RejectThrottledAuthentication(Response, retryAfter);
                return new EmptyResult();
            }
            if (result == CredentialChangeResult.Forbidden)
                return Forbid(WebAuthentication.Cookie);
            if (result != CredentialChangeResult.Success)
            {
                var code = result switch
                {
                    CredentialChangeResult.IncorrectCurrentPassword => "incorrect_current_password",
                    CredentialChangeResult.EmptyPassword => "empty_password",
                    CredentialChangeResult.UnchangedPassword => "unchanged_password",
                    CredentialChangeResult.CredentialsTooLong => "credentials_too_long",
                    CredentialChangeResult.UserNameTaken => "username_taken",
                    _ => null
                };
                return code is null ? Unauthorized() : BadRequest(new { code });
            }
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "Failed to save the new server credentials.");
            return Problem("Unable to update the server credentials.");
        }

        await HttpContext.SignOutAsync(WebAuthentication.Cookie);
        return NoContent();
    }
}
