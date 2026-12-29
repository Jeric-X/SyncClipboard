using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.Permissions;
using SyncClipboard.Core.Models.UserConfigs;

namespace SyncClipboard.Core.ViewModels;

public sealed class HistoryWindowPlacement(
    [FromKeyedServices(Env.RuntimeConfigName)] ConfigBase runtimeConfig, IServiceProvider services,
    ICaretPositionProvider caret, INativeWindowController foreground, IMousePositionProvider mouse)
{
    public bool FollowCaretPosition
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().FollowCaretPosition;
        set
        {
            if (value == FollowCaretPosition)
                return;
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { FollowCaretPosition = value });
            if (value)
                services.GetRequiredService<IPermissionProvider>().CheckAndRequest(PermissionCapability.ReadCaret);
        }
    }

    public bool FollowForegroundWindowScreen
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().FollowForegroundWindowScreen;
        set
        {
            if (value == FollowForegroundWindowScreen)
                return;
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { FollowForegroundWindowScreen = value });
            if (value)
                services.GetRequiredService<IPermissionProvider>().CheckAndRequest(PermissionCapability.ReadWindow);
        }
    }

    public bool FollowMousePosition
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().FollowMousePosition;
        set => runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { FollowMousePosition = value });
    }

    public bool Reposition(IHistoryWindow window)
    {
        if (FollowCaretPosition)
        {
            var position = caret.GetCaretPosition();
            if (position != null && window.SetNearCaretPosition(position))
            {
                return true;
            }
        }
        if (FollowForegroundWindowScreen)
        {
            var foregroundInfo = foreground.GetForegroundWindowDetail();
            if (foregroundInfo is { Bounds: { } bounds })
            {
                var centerX = bounds.X + (bounds.Width / 2);
                var centerY = bounds.Y + (bounds.Height / 2);
                if (window.SetPositionOnScreen(centerX, centerY))
                {
                    return true;
                }
            }
        }
        if (FollowMousePosition)
        {
            var position = mouse.GetMousePosition();
            if (position != null && window.SetNearMousePosition(position))
            {
                return true;
            }
        }
        return false;
    }
}
