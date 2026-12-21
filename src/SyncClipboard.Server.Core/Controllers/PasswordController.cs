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
public class PasswordController(ICredentialChecker checker, ServerDbContext db,
    ILogger<PasswordController> logger) : ControllerBase
{
    public sealed class PasswordChangeRequest
    {
        public required string CurrentPassword { get; init; }
        public required string NewPassword { get; init; }
    }

    [Authorize]
    [ChangesPassword]
    [HttpPost("api/password")]
    public IActionResult ChangePassword(PasswordChangeRequest request) => Change(request);

    [Authorize(Policy = WebAuthentication.Session)]
    [ChangesPassword]
    [HttpPut("api/account/password")]
    public async Task<IActionResult> ChangeWebPassword(PasswordChangeRequest request)
    {
        var result = Change(request);
        if (result is NoContentResult)
            await HttpContext.SignOutAsync(WebAuthentication.Cookie);

        return result;
    }

    private IActionResult Change(PasswordChangeRequest request)
    {
        if (checker is not DatabaseCredentialChecker credentials)
            return NotFound();

        try
        {
            var versionId = User.FindFirstValue(WebAuthentication.CredentialVersionClaim);
            var webSessionId = User.FindFirstValue(ClaimTypes.Sid);
            return credentials.ChangePassword(db, versionId, request.CurrentPassword, request.NewPassword, webSessionId)
                ? NoContent()
                : Unauthorized();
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
    }
}
