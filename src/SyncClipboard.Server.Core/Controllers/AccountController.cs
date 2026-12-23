using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Services.History;
using System.Security.Claims;
using System.Text;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AccountController(DatabaseCredentialChecker credentials,
    IOptionsMonitor<CookieAuthenticationOptions> options) : ControllerBase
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

        var source = AuthenticationSource.GetIpAddress(HttpContext);
        var (versionId, retryAfter) = credentials.Authenticate(source, request.UserName, request.Password);
        if (retryAfter > TimeSpan.Zero)
        {
            Web.RejectThrottledAuthentication(Response, retryAfter);
            return new EmptyResult();
        }
        if (versionId is null)
            return Unauthorized();

        var previous = await HttpContext.AuthenticateAsync(WebAuthentication.Cookie);
        var cookie = options.Get(WebAuthentication.Cookie);
        var now = (cookie.TimeProvider ?? TimeProvider.System).GetUtcNow();
        var expires = now + cookie.ExpireTimeSpan;
        var initial = credentials.PasswordChangeRequired;
        var previousId = previous.Principal?.FindFirstValue(ClaimTypes.Sid);
        var passwordBytes = Encoding.UTF8.GetByteCount(request.Password);
        if (credentials.StartWebSession(versionId, previousId, now, expires, passwordBytes) is not { } sessionId)
            return Unauthorized();

        var identity = new ClaimsIdentity(WebAuthentication.Cookie);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, HistoryService.HARD_CODED_USER_ID));
        identity.AddClaim(new Claim(ClaimTypes.Name, request.UserName));
        identity.AddClaim(new Claim(WebAuthentication.CredentialVersionClaim, versionId));
        identity.AddClaim(new Claim(ClaimTypes.Sid, sessionId));
        if (!initial)
            identity.AddClaim(new Claim(WebAuthentication.PasswordChanged, "true"));

        await HttpContext.SignInAsync(WebAuthentication.Cookie, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = !initial, IssuedUtc = now, ExpiresUtc = expires });
        return NoContent();
    }

    [Authorize(Policy = WebAuthentication.Session)]
    [HttpDelete("api/session")]
    public async Task<IActionResult> Logout()
    {
        credentials.EndWebSession(User.FindFirstValue(ClaimTypes.Sid)!);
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
