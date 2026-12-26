using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.User;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Controllers;

// Keep the controller out of default MVC discovery until multi-account login is enabled.
[ApiController]
[Route("api/admin/users")]
[Authorize(Policy = WebAuthentication.CookieOnly, Roles = WebAuthentication.OwnerRole)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None, Order = int.MinValue)]
internal sealed class UserManagementController(
    UserAccountService accounts, UserStateService states, DatabaseCredentialChecker credentials) : ControllerBase
{
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record CreateRequest(string UserName);

    private sealed record Summary(string UserId, string UserName, bool IsOwner, string State,
        bool PasswordChangeRequired, string Revision,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DeletionFailed);

    private static Summary ToSummary(UserSummary user)
    {
        var deleting = user.State is UserState.Deleting or UserState.DeletionFailed;
        return new(user.UserId, user.UserName, user.IsOwner, deleting ? "deleting" : user.State.ToString().ToLowerInvariant(),
            user.PasswordChangeRequired, user.Revision, deleting ? user.State == UserState.DeletionFailed : null);
    }

    [HttpGet]
    [AuditOperation("list_users")]
    public IActionResult List(CancellationToken token) => Execute(() =>
    {
        var users = accounts.List(User, token);
        ManagementAudit.For(HttpContext).Succeed();
        return Ok(users.Select(ToSummary));
    });

    [HttpPost]
    [RequestSizeLimit(4096)]
    [AuditOperation("create_user")]
    public IActionResult Create([FromBody] JsonElement body, CancellationToken token) => Execute(() =>
    {
        var request = body.Deserialize<CreateRequest>(Input);
        var (user, temporaryPassword) = accounts.Create(User, request?.UserName, token);
        ManagementAudit.For(HttpContext).Succeed(user.UserId);
        return StatusCode(201, new { user = ToSummary(user), temporaryPassword });
    });

    [HttpPost("{id}/reset-password")]
    [AuditOperation("reset_password")]
    public IActionResult ResetPassword(string id, CancellationToken token) => Execute(() =>
    {
        var (user, temporaryPassword) = accounts.ResetPassword(User, id, Request.RequireUserRevision(), token);
        ManagementAudit.For(HttpContext).Succeed(user.UserId);
        return Ok(new { user = ToSummary(user), temporaryPassword });
    });

    [HttpPost("{id}/disable")]
    [AuditOperation("disable_user")]
    public IActionResult Disable(string id, CancellationToken token) => ChangeState(id, UserState.Disabled, token);

    [HttpPost("{id}/enable")]
    [AuditOperation("enable_user")]
    public IActionResult Enable(string id, CancellationToken token) => ChangeState(id, UserState.Enabled, token);

    [HttpDelete("{id}")]
    [AuditOperation("delete_user")]
    public IActionResult Delete(string id, CancellationToken token) => ChangeState(id, UserState.Deleting, token);

    private IActionResult ChangeState(string id, UserState state, CancellationToken token) => Execute(() =>
    {
        states.ChangeState(User, id, Request.RequireUserRevision(), state, token);
        ManagementAudit.For(HttpContext).Succeed(id, state == UserState.Deleting ? "accepted" : "ok");
        return state == UserState.Deleting ? Accepted() : NoContent();
    });

    private IActionResult Execute(Func<IActionResult> operation)
    {
        try
        {
            return operation();
        }
        catch (UserManagementException ex)
        {
            AuditFailure(ex.Status, ex.Code);
            return StatusCode(ex.Status, new { ex.Code });
        }
        catch (JsonException)
        {
            return BadRequest(new { code = "invalid_request" });
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            AuditFailure(500, "user_storage_error");
            return StatusCode(500, new { code = "user_storage_error" });
        }
    }

    private void AuditFailure(int status, string code)
    {
        var audit = ManagementAudit.For(HttpContext);
        if (status != 404 && RouteData.Values["id"] is string id && credentials.GetAccountVersion(id) is not null)
            audit.TargetId = id;
        audit.RejectOrFail(status, code);
    }
}

internal static class UserRevisionHeaders
{
    internal static string RequireUserRevision(this HttpRequest request)
    {
        var match = request.Headers.IfMatch.ToString();
        if (match.Length == 0)
            throw new UserManagementException(428, "revision_required");
        if (match.Length != 34 || match[0] != '"' || match[^1] != '"' || !Guid.TryParseExact(match[1..^1], "N", out _))
            throw new UserManagementException(400, "invalid_revision");
        return match[1..^1];
    }
}
