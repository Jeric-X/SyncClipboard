using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.UserServices;
using SyncClipboard.Core.Utilities.Keyboard;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

/// <summary>Clipboard copy and paste operations for history records.</summary>
public sealed class HistoryClipboard([FromKeyedServices(Env.RuntimeConfigName)] ConfigBase runtimeConfig,
    HistoryRecordActions actions, LocalClipboardSetter localClipboardSetter, VirtualKeyboard keyboard,
    ForegroundWindowTrackingService foreground, HistoryOperationRunner operations, ILogger logger,
    HistoryManager historyManager, HistoryNotifications notifications)
{
    private IHistoryWindow window = null!;
    private Action scrollToTop = null!;

    internal void Attach(IHistoryWindow window, Action scrollToTop)
    {
        this.window = window;
        this.scrollToTop = scrollToTop;
    }

    internal async Task RunQuickActionAsync(HistoryQuickAction action, HistoryRecordKey target, Hotkey hotkey)
    {
        try
        {
            var paste = action == HistoryQuickAction.Paste && TryReleasePasteShortcut(hotkey);
            var record = await operations.RunAsync("load history record",
                token => historyManager.GetHistoryRecord(target.Hash, target.Type, token), canceledResult: null);
            if (record is { IsDeleted: false })
                await CopyAsync(new HistoryRecordVM(record), paste);
        }
        catch (Exception ex)
        {
            await logger.WriteAsync("Failed to run history quick action:", ex.Message);
        }
    }

    private HistoryWindowConfig Settings => runtimeConfig.GetConfig<HistoryWindowConfig>();

    private static readonly TimeSpan ForegroundActivationTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ForegroundCheckInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan PasteDispatchDelay = TimeSpan.FromMilliseconds(150);

    public async Task CopyAsync(HistoryRecordVM record, bool paste, Hotkey? shortcut = null)
    {
        var operationName = paste ? "paste history record" : "copy history record";
        try
        {
            if (paste && shortcut is not null)
                paste = TryReleasePasteShortcut(shortcut);
            await operations.RunAsync(
                operationName,
                token => CopyToClipboard(record, paste, token));
        }
        catch (Exception ex)
        {
            await logger.WriteAsync($"Failed to {operationName}:", ex.Message);
        }
    }

    private async Task CopyToClipboard(HistoryRecordVM record, bool paste, CancellationToken token)
    {
        if (await actions.GetLocalProfileAsync(record, token) is not { } profile)
        {
            notifications.Show(I18n.Strings.UnableToCopyByMissingFile);
            return;
        }

        // Copy closes first. Paste needs to write the clipboard before restoring the target window.
        if (!paste)
            HideUnlessTopmost();
        await localClipboardSetter.Set(profile, token);
        if (paste)
            await PasteToLastExternalWindowAsync(token);
    }

    private bool HideUnlessTopmost()
    {
        var settings = Settings;
        if (settings.IsTopmost)
            return false;

        if (settings.ScrollToTopOnReopen)
            scrollToTop();
        window.Hide();
        return true;
    }

    private bool TryReleasePasteShortcut(Hotkey shortcut)
    {
        try
        {
            keyboard.ReleaseKeys(shortcut);
            return true;
        }
        catch (Exception ex)
        {
            logger.Write($"Failed to release history shortcut: {ex.Message}");
            return false;
        }
    }

    private async Task PasteToLastExternalWindowAsync(CancellationToken token)
    {
        if (HideUnlessTopmost())
        {
            await PasteAfterHistoryWindowHiddenOrClosedAsync(token);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            await PasteWithTemporarilyHiddenHistoryWindowAsync(token);
            return;
        }

        var activationRequested = foreground.TryActivateLastExternalWindow();
        if (activationRequested)
        {
            if (await AsyncRunner.WaitForConditionAsync(
                foreground.IsLastActivationTargetForeground,
                ForegroundActivationTimeout,
                ForegroundCheckInterval,
                token))
            {
                logger.Write("Paste target became foreground; sending paste shortcut.");
                keyboard.Paste();
                // Native key events are consumed asynchronously on macOS. Do not
                // take focus back until the target has received the full shortcut.
                await Task.Delay(PasteDispatchDelay, CancellationToken.None);
                window.Show(activate: true);
                logger.Write("History window focus restored after paste.");
                return;
            }

            logger.Write("Foreground window activation was accepted but could not be confirmed; using paste fallback.");
        }

        await PasteWithTemporarilyHiddenHistoryWindowAsync(token);
    }

    private async Task PasteWithTemporarilyHiddenHistoryWindowAsync(CancellationToken token)
    {
        var pasted = await RunTemporarilyHiddenAsync(async () =>
        {
            logger.Write("History window hidden for paste.");
            await PasteAfterHistoryWindowHiddenOrClosedAsync(token);
        }, token);
        if (!pasted)
        {
            logger.Write("Paste was canceled because the history window could not be hidden.");
            return;
        }
        logger.Write("History window restored after paste.");
    }

    private async Task<bool> RunTemporarilyHiddenAsync(
        Func<Task> operation,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(operation);
        token.ThrowIfCancellationRequested();
        if (!window.IsVisible)
        {
            return false;
        }

        var wasActive = window.IsActive;
        window.Hide();
        try
        {
            await operation();
            return true;
        }
        finally
        {
            window.Show(wasActive);
        }
    }

    private async Task PasteAfterHistoryWindowHiddenOrClosedAsync(CancellationToken token)
    {
        await Task.Delay(GetPasteDelayAfterWindowHidden(), token);
        logger.Write("History window hidden or closed; sending fallback paste shortcut.");
        keyboard.Paste();
        // SharpHook posts native keyboard events synchronously, but macOS handles
        // them asynchronously. Keep the history window hidden until the target
        // has had enough time to consume the complete key-down/key-up sequence.
        await Task.Delay(PasteDispatchDelay, CancellationToken.None);
        logger.Write("Fallback paste dispatch delay completed.");
    }

    private TimeSpan GetPasteDelayAfterWindowHidden()
    {
        var milliseconds = Settings.PasteDelayAfterWindowHiddenMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
    }
}
