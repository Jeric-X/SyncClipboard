using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Log;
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
        [SkipRequestLogging]
        public required string UserName { get; init; }
        [SkipRequestLogging]
        public required string Password { get; init; }
    }

    // A previous cookie is read only to replace that session. Its revocation must not abort this login.
    [ChangesCredentials]
    [HttpPost("api/session")]
    [Consumes("application/json")]
    [RequestSizeLimit(256 * 1024)]
    [RequireWebRequestHeader]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = AuthenticationSource.GetIpAddress(HttpContext);
        var (account, retryAfter) = credentials.Authenticate(source, request.UserName, request.Password);
        if (retryAfter > TimeSpan.Zero)
        {
            Web.RejectThrottledAuthentication(Response, retryAfter);
            return new EmptyResult();
        }
        if (account is null)
            return Unauthorized();

        var previous = await HttpContext.AuthenticateAsync(WebAuthentication.Cookie);
        var cookie = options.Get(WebAuthentication.Cookie);
        var now = (cookie.TimeProvider ?? TimeProvider.System).GetUtcNow();
        var expires = now + cookie.ExpireTimeSpan;
        var initial = account.PasswordChangeRequired;
        var previousUserId = previous.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var previousId = previous.Principal?.FindFirstValue(ClaimTypes.Sid);
        var passwordBytes = Encoding.UTF8.GetByteCount(request.Password);
        var sessionId = credentials.StartWebSession(account, previousUserId, previousId, now, expires, passwordBytes, token);
        if (sessionId is null)
            return Unauthorized();

        var identity = WebAuthentication.CreateIdentity(WebAuthentication.Cookie, account);
        identity.AddClaim(new Claim(ClaimTypes.Sid, sessionId));
        // A page can identify its login without learning the session ID or reading the cookie.
        var marker = Guid.NewGuid().ToString("N");
        identity.AddClaim(new Claim(WebAuthentication.SessionMarker, marker));
        if (!initial)
            identity.AddClaim(new Claim(WebAuthentication.PasswordChanged, "true"));

        await HttpContext.SignInAsync(WebAuthentication.Cookie, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = !initial, IssuedUtc = now, ExpiresUtc = expires });
        Response.Headers[WebAuthentication.SessionMarker] = marker;
        return NoContent();
    }

    [Authorize(Policy = WebAuthentication.Session)]
    [HttpDelete("api/session")]
    public async Task<IActionResult> Logout()
    {
        credentials.EndWebSession(User.GetUserId(), User.FindFirstValue(ClaimTypes.Sid)!);
        await HttpContext.SignOutAsync(WebAuthentication.Cookie);
        return NoContent();
    }

    [Authorize(Policy = WebAuthentication.Session)]
    [HttpGet("api/account")]
    public IActionResult Account()
    {
        Response.Headers[WebAuthentication.SessionMarker] = User.FindFirstValue(WebAuthentication.SessionMarker);
        return Ok(new
        {
            UserName = User.Identity!.Name,
            IsOwner = User.IsInRole(WebAuthentication.OwnerRole),
            PasswordChangeRequired = !User.HasClaim(WebAuthentication.PasswordChanged, "true")
        });
    }
}

// Require a CORS preflight for cross-origin scripts before Login authenticates the credentials.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequireWebRequestHeaderAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!WebAuthentication.HasRequestHeader(context.HttpContext.Request))
            context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
    }
}
