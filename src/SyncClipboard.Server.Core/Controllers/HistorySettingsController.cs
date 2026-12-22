using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using System.Data.Common;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[Route("api/account/history-settings")]
[Authorize(Policy = WebAuthentication.Cookie)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HistorySettingsController(UserHistorySettingsService service,
    ILogger<HistorySettingsController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<UserHistorySettings>> Get(CancellationToken token)
    {
        if (User.FindFirstValue(ClaimTypes.NameIdentifier) is not { } userId)
            return Unauthorized();

        var settings = await service.GetAsync(userId, token);
        return settings is null ? NotFound() : Ok(settings);
    }

    [HttpPut]
    [Consumes("application/json")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Put(UserHistorySettings settings, CancellationToken token)
    {
        if (User.FindFirstValue(ClaimTypes.NameIdentifier) is not { } userId)
            return Unauthorized();

        // The cleanup cutoff must be representable as a UTC DateTime.
        if (settings.HistoryRetentionMinutes > DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute)
            return BadRequest();

        try
        {
            return await service.SaveAsync(userId, settings, token) ? NoContent() : NotFound();
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "Failed to save history settings.");
            return Problem("Unable to update history settings.");
        }
    }
}
