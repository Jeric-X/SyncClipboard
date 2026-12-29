using CommunityToolkit.Mvvm.ComponentModel;

namespace SyncClipboard.Core.ViewModels;

public sealed partial class HistoryNotifications : ObservableObject, IDisposable
{
    [ObservableProperty]
    private bool showInfoBar;

    [ObservableProperty]
    private string infoBarMessage = string.Empty;

    private CancellationTokenSource? timeout;

    public void Show(string message)
    {
        InfoBarMessage = message;
        ShowInfoBar = true;
        CancelTimeout();
        timeout = new();
        _ = HideAfterDelayAsync(timeout.Token);
    }

    private async Task HideAfterDelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), token);
            token.ThrowIfCancellationRequested();
            ShowInfoBar = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose() => CancelTimeout();

    private void CancelTimeout()
    {
        timeout?.Cancel();
        timeout?.Dispose();
        timeout = null;
    }
}
