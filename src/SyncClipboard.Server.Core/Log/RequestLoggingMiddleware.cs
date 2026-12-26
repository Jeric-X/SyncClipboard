using System.Security.Claims;

namespace SyncClipboard.Server.Core.Log;

internal sealed class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger,
    string routeParameter)
{
    public async Task InvokeAsync(HttpContext http)
    {
        var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        var status = StatusCodes.Status500InternalServerError;
        string? exceptionType = null;
        try
        {
            await next(http);
            status = http.Response.StatusCode;
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex)
        {
            // Kestrel may reject the body before setting the response status.
            status = ex.StatusCode;
            throw;
        }
        catch (Exception ex)
        {
            // Exception messages may contain request data.
            exceptionType = ex.GetType().Name;
            throw;
        }
        finally
        {
            var result = status switch
            {
                >= 200 and < 300 => "success",
                >= 400 and < 500 => "denied",
                _ => "failed"
            };
            var actor = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var target = status is 401 or 403 or 404 ? null : http.Request.RouteValues[routeParameter] as string;
            logger.LogOperation(actor, target, $"{http.Request.Method} {route}", result, exceptionType ?? $"http_{status}");
        }
    }
}
