using Microsoft.AspNetCore.Mvc.Controllers;
using SyncClipboard.Server.Core.Controllers;

namespace SyncClipboard.Server.Core.Log;

internal static class RequestLogging
{
    internal static void UseRequestLogging(this IApplicationBuilder app)
    {
        app.UseWhen(ShouldLogRequest, branch => ServerLogging.ConfigureRequestLogging(branch,
            values => values["id"] as string ?? values["userId"] as string));
    }

    private static bool ShouldLogRequest(HttpContext http)
    {
        if (http.Request.Path.StartsWithSegments(Constants.SignalRConstants.HubPath))
            return false;

        var action = http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        if (action is null)
            return true;

        var controller = action.ControllerTypeInfo.AsType();
        if (controller == typeof(SyncClipboardController))
        {
            // History sync polls the server clock even when there are no changes.
            return action.MethodInfo.Name is not (nameof(SyncClipboardController.GetServerTime)
                or nameof(SyncClipboardController.GetSyncProfile) or nameof(SyncClipboardController.PutSyncProfile)
                or nameof(SyncClipboardController.PropfindRoot)
                or nameof(SyncClipboardController.FileFolderEnsure) or nameof(SyncClipboardController.DeleteFileFolder)
                or nameof(SyncClipboardController.GetFileFromFolder) or nameof(SyncClipboardController.PutFileToFolder));
        }
        return controller != typeof(HistoryController) || action.MethodInfo.Name is not (
            nameof(HistoryController.Get) or nameof(HistoryController.GetTransferData) or nameof(HistoryController.QueryHistory)
            or nameof(HistoryController.Put) or nameof(HistoryController.Update));
    }
}
