using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Log;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class EncryptionController(EncryptionModeService modes, DatabaseCredentialChecker credentials) : ControllerBase
{
    public sealed record CheckRequest(string Check, string Salt);

    public class PasswordRequest
    {
        [SkipRequestLogging]
        public required string CurrentPassword { get; init; }
    }

    public sealed class SwitchRequest : PasswordRequest
    {
        public required bool Enabled { get; init; }
    }

    [Authorize]
    [SkipRequestLogging]
    [HttpPut("api/encryption/check")]
    [Consumes("application/json")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> SetCheck(CheckRequest request)
    {
        if (!EncryptionMode.IsValidCheck(request.Check) || !EncryptionMode.IsValidSalt(request.Salt))
            return BadRequest();

        var result = await modes.SetCheckAsync(HttpContext, request.Check, request.Salt);
        return result is null ? Conflict() : Ok(result);
    }

    [Authorize(Policy = WebAuthentication.CookieOnly)]
    [HttpGet("api/account/encryption")]
    public async Task<IActionResult> GetMode() => Settings(await modes.GetForSettingsAsync(HttpContext));

    [Authorize(Policy = WebAuthentication.CookieOnly)]
    [SkipRequestLogging]
    [HttpPost("api/account/encryption")]
    [Consumes("application/json")]
    [RequestSizeLimit(256 * 1024)]
    public async Task<IActionResult> Switch(SwitchRequest request, CancellationToken token)
    {
        if (VerifyPassword(request.CurrentPassword, token) is { } error)
            return error;
        return Result(await modes.ChangeAsync(HttpContext, request.Enabled));
    }

    [Authorize(Policy = WebAuthentication.CookieOnly)]
    [SkipRequestLogging]
    [HttpPost("api/account/encryption/reset")]
    [Consumes("application/json")]
    [RequestSizeLimit(256 * 1024)]
    public async Task<IActionResult> Reset(PasswordRequest request, CancellationToken token)
    {
        if (VerifyPassword(request.CurrentPassword, token) is { } error)
            return error;
        return Result(await modes.ChangeAsync(HttpContext, enabled: null));
    }

    private IActionResult Result(EncryptionMode? mode) => mode is null
        ? Conflict(new { code = "encryption_changed" })
        : Settings(mode);

    private OkObjectResult Settings(EncryptionMode? mode) => Ok(new
    {
        Enabled = mode?.Enabled ?? true,
        AwaitingInitialization = mode is { Enabled: true, Pending: false, Check: null },
        Issue = mode switch { null => "invalid", { Pending: true } => "pending", _ => null }
    });

    private IActionResult? VerifyPassword(string password, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = AuthenticationSource.GetIpAddress(HttpContext);
        var (account, retryAfter) = credentials.Authenticate(source, User.Identity!.Name!, password);
        if (retryAfter > TimeSpan.Zero)
        {
            Web.RejectThrottledAuthentication(Response, retryAfter);
            return new EmptyResult();
        }
        if (account is null || account.UserId != User.GetUserId()
            || account.VersionId != User.FindFirstValue(WebAuthentication.CredentialVersionClaim))
            return BadRequest(new { code = "incorrect_current_password" });

        return null;
    }
}
