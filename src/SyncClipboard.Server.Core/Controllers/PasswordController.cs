using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Utilities;
using System.Data.Common;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[Consumes("application/json")]
[RequestSizeLimit(256 * 1024)]
public class PasswordController(DatabaseCredentialChecker credentials, ServerDbContext db,
    ILogger<PasswordController> logger) : ControllerBase
{
    public sealed class PasswordChangeRequest
    {
        public required string CurrentPassword { get; init; }
        public required string NewPassword { get; init; }
    }

    [Authorize(Policy = WebAuthentication.Session)]
    [ChangesPassword]
    [HttpPut("api/account/password")]
    public async Task<IActionResult> ChangePassword(PasswordChangeRequest request)
    {
        try
        {
            var versionId = User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
            var webSessionId = User.FindFirstValue(ClaimTypes.Sid);
            if (!credentials.ChangePassword(db, versionId, webSessionId, request.CurrentPassword, request.NewPassword))
                return Unauthorized();
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "Failed to save the new server password.");
            return Problem("Unable to update the server credentials.");
        }

        await HttpContext.SignOutAsync(WebAuthentication.Cookie);
        return NoContent();
    }
}
