using Microsoft.AspNetCore.Http.Features;
using System.Security.Claims;

namespace SyncClipboard.Server.Core;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class AuditOperationAttribute(string operation) : Attribute
{
    public string Operation { get; } = operation;
}

internal sealed class ManagementAudit(ILogger<ManagementAudit> logger, string operation, string actor,
    HttpContext? request = null) : IDisposable
{
    private bool _finished;
    internal string? TargetId { get; set; }
    internal (string Result, string Reason) OutcomeOnDispose { private get; set; } = ("failed", "operation_failed");

    internal static async Task TrackAsync(HttpContext http, RequestDelegate next)
    {
        var action = http.GetEndpoint()?.Metadata.GetMetadata<AuditOperationAttribute>();
        if (action is null)
        {
            await next(http);
            return;
        }

        // Authorization and model binding may reject the request before the action runs.
        var logger = http.RequestServices.GetRequiredService<ILogger<ManagementAudit>>();
        using var audit = new ManagementAudit(logger, action.Operation, "@anonymous", http);
        http.Features.Set(audit);
        try
        {
            await next(http);
            if (!audit._finished)
                audit.RejectOrFail(http.Response.StatusCode);
        }
        catch (BadHttpRequestException ex)
        {
            // Kestrel may reject the request body before it sets the response status.
            audit.RejectOrFail(ex.StatusCode);
            throw;
        }
        catch (OperationCanceledException)
        {
            audit.Finish("failed", "cancelled");
            throw;
        }
    }

    internal static ManagementAudit For(HttpContext http) => http.Features.GetRequiredFeature<ManagementAudit>();

    internal void Succeed(string? target = null, string reason = "ok")
    {
        TargetId = target ?? TargetId;
        Finish("success", reason);
    }

    internal void RejectOrFail(int status, string? reason = null)
    {
        Finish(status is >= 400 and < 500 ? "denied" : "failed", reason ?? status switch
        {
            400 => "invalid_request",
            401 => "unauthorized",
            403 => "forbidden",
            404 => "user_not_found",
            409 => "conflict",
            413 => "request_too_large",
            415 => "unsupported_media_type",
            503 => "storage_unavailable",
            _ => "operation_failed"
        });
    }

    // A committed write stays successful even if the response or the local password display fails.
    internal void Finish(string result, string reason)
    {
        if (_finished)
            return;
        _finished = true;
        var user = request?.User;
        var source = user?.Identity?.IsAuthenticated == true ? ValidId(user.FindFirstValue(ClaimTypes.NameIdentifier)) : null;
        try
        {
            logger.LogWarning(new EventId(2700, "ManagementAudit"),
                "Management audit {TimestampUtc:O} actor={Actor} target={TargetId} operation={Operation} result={Result} reason={Reason}",
                DateTimeOffset.UtcNow, source ?? actor, ValidId(TargetId), operation, result, reason);
        }
        catch (Exception)
        {
            // A failing log provider must not change an account operation or interrupt cleanup.
        }
    }

    private static string? ValidId(string? id) =>
        id is { Length: > 0 and <= 255 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;

    public void Dispose() => Finish(OutcomeOnDispose.Result, OutcomeOnDispose.Reason);
}
