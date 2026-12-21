using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Utilities;
using System.Data.Common;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[Authorize]
[Route("api/password")]
public class PasswordController(ICredentialChecker checker, ServerDbContext db,
    ILogger<PasswordController> logger) : ControllerBase
{
    public sealed class PasswordChangeRequest
    {
        public required string CurrentPassword { get; init; }
        public required string NewPassword { get; init; }
    }

    [HttpPost]
    [Consumes("application/json")]
    [RequestSizeLimit(256 * 1024)]
    public IActionResult ChangePassword(PasswordChangeRequest request)
    {
        if (checker is not DatabaseCredentialChecker credentials)
            return NotFound();

        try
        {
            var sessionId = User.FindFirstValue(ClaimTypes.Sid);
            return credentials.ChangePassword(db, sessionId, request.CurrentPassword, request.NewPassword)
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
