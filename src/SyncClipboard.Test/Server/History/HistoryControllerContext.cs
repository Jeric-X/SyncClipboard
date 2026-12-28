using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SyncClipboard.Server.Core.Services.History;
using System.Security.Claims;

namespace SyncClipboard.Test.Server.History;

internal static class HistoryControllerContext
{
    public static ControllerContext Create(CancellationToken token, string userId = HistoryService.HARD_CODED_USER_ID)
    {
        var id = new Claim(ClaimTypes.NameIdentifier, userId);
        var identity = new ClaimsIdentity([id], "Basic");
        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity), RequestAborted = token }
        };
    }
}
