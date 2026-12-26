using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Services.User;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[Authorize(Policy = WebAuthentication.CookieOnly)]
// Apply before MVC can short-circuit an invalid request body.
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None, Order = int.MinValue)]
[RequestSizeLimit(4096)]
public sealed class StorageController(StorageQuotaService quotas, HistoryService history,
    DatabaseCredentialChecker credentials, ILogger<StorageController> logger) : ControllerBase
{
    private const string Account = "api/account/storage";
    private const string Admin = "api/admin/storage";
    private const string Target = Admin + "/users/{userId}";
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false
    };

    [HttpGet(Account)]
    public Task<IActionResult> GetAccount(CancellationToken token) => GetUserAsync(User.GetUserId(), false, token);

    [Authorize(Roles = WebAuthentication.OwnerRole)]
    [HttpGet(Target)]
    public Task<IActionResult> GetUser(string userId, CancellationToken token) => GetUserAsync(userId, true, token);

    private Task<IActionResult> GetUserAsync(string userId, bool includeOverrides, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var quota = await quotas.GetUserAsync(userId, token);
            if (quota is null)
                return NotFound();

            var bytes = await quotas.GetUserUsedBytesAsync(userId, token);
            if (bytes is null)
                return Unavailable();

            var usage = await UsageAsync(userId, bytes.Value, token);
            return includeOverrides
                ? Ok(new { usage, quota.EffectiveLimits, quota.Overrides })
                : Ok(new { usage, quota.EffectiveLimits });
        });

    [Authorize(Roles = WebAuthentication.OwnerRole)]
    [HttpGet(Admin)]
    public Task<IActionResult> GetInstance(CancellationToken token) => ExecuteAsync(async () =>
    {
        var quota = await quotas.GetInstanceAsync(token);
        var bytes = await quotas.GetInstanceUsedBytesAsync(token);
        var usage = await UsageAsync(null, bytes, token);
        return Ok(new { usage, quota.InstanceBytes, quota.Defaults });
    });

    [Authorize(Roles = WebAuthentication.OwnerRole)]
    [HttpPut(Admin + "/limits")]
    [AuditOperation("set_instance_limits")]
    public Task<IActionResult> SaveLimits([FromBody] JsonElement body, CancellationToken token) => ExecuteAsync(async () =>
    {
        var limits = body.Deserialize<InstanceQuota>(Input);
        if (limits is null)
            return BadRequest();

        await quotas.SaveInstanceAsync(limits, token);
        ManagementAudit.For(HttpContext).Succeed();
        return Ok(limits);
    });

    [Authorize(Roles = WebAuthentication.OwnerRole)]
    [HttpPut(Target)]
    [AuditOperation("set_user_limits")]
    public Task<IActionResult> SaveOverrides(string userId, [FromBody] JsonElement body, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var overrides = body.Deserialize<UserQuotaOverrides>(Input);
            if (overrides is null)
                return BadRequest();

            // UserOperations holds the target until this request ends, preventing deletion and ID reuse.
            if (Request.RequireUserRevision() != credentials.GetAccountVersion(userId))
                throw new UserManagementException(412, "stale_revision");

            if (!await quotas.SaveOverridesAsync(userId, overrides, token))
                return NotFound();

            ManagementAudit.For(HttpContext).Succeed();
            return Ok(overrides);
        });

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RecalculateRequest;

    [HttpPost(Account + "/recalculate")]
    public Task<IActionResult> RecalculateAccount([FromBody] RecalculateRequest _, CancellationToken token) =>
        RecalculateAsync(User.GetUserId(), token);

    [Authorize(Roles = WebAuthentication.OwnerRole)]
    [HttpPost(Target + "/recalculate")]
    public Task<IActionResult> RecalculateUser([FromRoute] string userId, [FromBody] RecalculateRequest _,
        CancellationToken token) => RecalculateAsync(userId, token);

    private Task<IActionResult> RecalculateAsync(string userId, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var bytes = await quotas.RecalculateUsageAsync(history, userId, token);
            return bytes is null ? NotFound() : Ok(new { usage = await UsageAsync(userId, bytes.Value, token) });
        });

    private sealed record Usage(long UsedBytes, long ActiveHistoryCount, DateTimeOffset MeasuredAt, string State);

    private async Task<Usage> UsageAsync(string? userId, long usedBytes, CancellationToken token)
    {
        var count = await history.CountActiveAsync(userId, token);
        return new Usage(usedBytes, count, DateTimeOffset.UtcNow, "ready");
    }

    private async Task<IActionResult> ExecuteAsync(Func<Task<IActionResult>> operation)
    {
        if (Request.Query.Count != 0)
            return BadRequest();

        try
        {
            return await operation();
        }
        catch (UserManagementException ex)
        {
            HttpContext.Features.Get<ManagementAudit>()?.RejectOrFail(ex.Status, ex.Code);
            return StatusCode(ex.Status, new { ex.Code });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return BadRequest();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or DbException or OverflowException)
        {
            logger.LogError(ex, "Storage usage or quota is unavailable.");
            return Unavailable();
        }
    }

    private ObjectResult Unavailable() => Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
        extensions: new Dictionary<string, object?> { ["code"] = "storage_unavailable" });
}
