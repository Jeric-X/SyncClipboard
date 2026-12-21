using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Services.History;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AccountController(ICredentialChecker checker) : ControllerBase
{
    public sealed class LoginRequest
    {
        public required string UserName { get; init; }
        public required string Password { get; init; }
    }

    [HttpPost("api/session")]
    [Consumes("application/json")]
    [RequestSizeLimit(256 * 1024)]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        if (!WebAuthentication.HasRequestHeader(Request))
            return StatusCode(StatusCodes.Status403Forbidden);

        if (checker is not DatabaseCredentialChecker credentials ||
            credentials.Authenticate(request.UserName, request.Password) is not { } sessionId)
            return Unauthorized();

        var identity = new ClaimsIdentity(WebAuthentication.Cookie);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, HistoryService.HARD_CODED_USER_ID));
        identity.AddClaim(new Claim(ClaimTypes.Name, request.UserName));
        identity.AddClaim(new Claim(ClaimTypes.Sid, sessionId));
        if (!credentials.PasswordChangeRequired)
            identity.AddClaim(new Claim(WebAuthentication.PasswordChanged, "true"));

        await HttpContext.SignInAsync(WebAuthentication.Cookie, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = true });
        return NoContent();
    }

    [Authorize(Policy = WebAuthentication.Session)]
    [HttpDelete("api/session")]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(WebAuthentication.Cookie);
        return NoContent();
    }

    [Authorize(Policy = WebAuthentication.Session)]
    [HttpGet("api/account")]
    public IActionResult Account() => Ok(new
    {
        UserName = User.Identity!.Name,
        PasswordChangeRequired = !User.HasClaim(WebAuthentication.PasswordChanged, "true")
    });
}
