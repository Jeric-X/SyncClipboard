using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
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
    ILogger<StorageController> logger) : ControllerBase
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
    public Task<IActionResult> SaveLimits([FromBody] JsonElement body, CancellationToken token) => ExecuteAsync(async () =>
    {
        var limits = body.Deserialize<InstanceQuota>(Input);
        if (limits is null)
            return BadRequest();

        await quotas.SaveInstanceAsync(limits, token);
        return Ok(limits);
    });

    [Authorize(Roles = WebAuthentication.OwnerRole)]
    [TrackStorageTarget]
    [HttpPut(Target)]
    public Task<IActionResult> SaveOverrides(string userId, [FromBody] JsonElement body, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var overrides = body.Deserialize<UserQuotaOverrides>(Input);
            if (overrides is null)
                return BadRequest();

            return await quotas.SaveOverridesAsync(userId, overrides, token) ? Ok(overrides) : NotFound();
        });

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RecalculateRequest;

    [HttpPost(Account + "/recalculate")]
    public Task<IActionResult> RecalculateAccount([FromBody] RecalculateRequest _, CancellationToken token) =>
        RecalculateAsync(User.GetUserId(), token);

    [Authorize(Roles = WebAuthentication.OwnerRole)]
    [TrackStorageTarget]
    [HttpPost(Target + "/recalculate")]
    public Task<IActionResult> RecalculateUser([FromRoute] string userId, [FromBody] RecalculateRequest _,
        CancellationToken token) => RecalculateAsync(userId, token);

    private Task<IActionResult> RecalculateAsync(string userId, CancellationToken token) =>
        ExecuteAsync(async () =>
        {
            var bytes = await quotas.RecalculateUsageAsync(history, userId, token);
            return bytes is null ? NotFound() : Ok(new { usage = await UsageAsync(userId, bytes.Value, token) });
        });

    // Track the target before MVC reads the body. A slow administrator request must
    // not deliver an old quota to an account created later with the same ID.
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class TrackStorageTargetAttribute : Attribute, IAsyncResourceFilter
    {
        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            var http = context.HttpContext;
            var id = (string)context.RouteData.Values["userId"]!;
            http.Response.Headers.CacheControl = "no-store";
            using var work = http.RequestServices.GetRequiredService<UserRequestTracker>().TryTrack(id);
            if (work is null)
            {
                context.Result = new ConflictResult();
                return;
            }

            var service = http.RequestServices.GetRequiredService<StorageQuotaService>();
            try
            {
                var state = await service.GetStateAsync(id, http.RequestAborted);
                if (state is null or UserState.Deleting)
                {
                    context.Result = state is null ? new NotFoundResult() : new ConflictResult();
                    return;
                }
            }
            catch (DbException)
            {
                context.Result = new ObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status503ServiceUnavailable,
                    Extensions = { ["code"] = "storage_unavailable" }
                });
                return;
            }
            await next();
        }
    }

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
        catch (UserDeletingException)
        {
            return Conflict();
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
