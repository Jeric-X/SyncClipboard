using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using NativeNotification.Interface;
using SyncClipboard.Core.AbstractClasses;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.ViewModels;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SyncClipboard.WinUI3.Views;

internal sealed class TrayIconImpl : TrayIconBase<BitmapImage>, IDisposable
{
    private readonly TaskbarIcon _trayIcon;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _animationTimer = new() { Interval = AnimationInterval };
    private readonly ServiceStatusViewModel _serviceStatusViewModel;
    protected override ServiceStatusViewModel? ServiceStatusViewModel => _serviceStatusViewModel;

    private readonly BitmapImage defaultIcon = new BitmapImage(new Uri("ms-appx:///Assets/default.ico"));
    private readonly BitmapImage defaultInactiveIcon = new BitmapImage(new Uri("ms-appx:///Assets/default-inactive.ico"));
    private readonly BitmapImage errorIcon = new BitmapImage(new Uri("ms-appx:///Assets/erro.ico"));
    private readonly BitmapImage errorInactiveIcon = new BitmapImage(new Uri("ms-appx:///Assets/erro-inactive.ico"));
    protected override BitmapImage DefaultIcon => defaultIcon;
    protected override BitmapImage DefaultInactiveIcon => defaultInactiveIcon;
    protected override BitmapImage ErrorIcon => errorIcon;
    protected override BitmapImage ErrorInactiveIcon => errorInactiveIcon;
    protected override int MaxToolTipLenth => 1024;

    public TrayIconImpl(TaskbarIcon trayIcon, ServiceStatusViewModel serviceStatusViewModel)
    {
        _trayIcon = trayIcon;
        _trayIcon.IconSource = defaultIcon;
        _animationTimer.Tick += (_, _) => ShowNextFrame();
        _trayIcon.NoLeftClickDelay = true;
        _trayIcon.LeftClickCommand = new RelayCommand(OnRawLeftClicked);
        _trayIcon.DoubleClickCommand = new RelayCommand(OnRawLeftClicked);
        _serviceStatusViewModel = serviceStatusViewModel;
    }

    public override void Create() => DelegateExtention.SafeFireAndForget(
        () => CreateWithRetryAsync(() => _trayIcon.ForceCreate(false), App.Current.AppCore.NotificationManager,
            App.Current.Logger, Task.Delay, _lifetime.Token),
        nameof(TrayIconImpl));

    internal static async Task CreateWithRetryAsync(
        Action create, INotificationManager notifications, ILogger logger,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken token)
    {
        const int maxRetries = 60;
        for (int retry = 0; !token.IsCancellationRequested; retry++)
        {
            try
            {
                create.Invoke();
                return;
            }
            catch (InvalidOperationException ex)
            {
                if (retry == maxRetries)
                {
                    logger.Write(nameof(TrayIconImpl), $"Tray icon creation failed after {retry} retries. {ex}");
                    notifications.ShowText(Core.Commons.Env.SoftName, Strings.TrayIconCreationFailed);
                    return;
                }
                if (retry == 0)
                    logger.Write(nameof(TrayIconImpl), $"Tray icon creation failed. Retrying. {ex.Message}");
            }

            // Resume on the UI thread without blocking the rest of startup.
            try
            {
                await delay.Invoke(TimeSpan.FromSeconds(1), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _animationTimer.Stop();
    }

    protected override void PostToUIThread(Action action) => _trayIcon.DispatcherQueue.TryEnqueue(action.Invoke);
    protected override void StartAnimationTimer() => _animationTimer.Start();
    protected override void StopAnimationTimer() => _animationTimer.Stop();
    protected override void SetIcon(BitmapImage icon) => _trayIcon.IconSource = icon;

    protected override void SetToolTip(string text)
    {
        try
        {
            _trayIcon.ToolTipText = text;
        }
        catch (Exception ex)
        {
            App.Current.Logger?.Write(nameof(TrayIconImpl), $"Skipped tray tooltip update. {ex}");
        }
    }

    protected override BitmapImage[] UploadIcons()
    {
        return Enumerable.Range(1, 17)
            .Select(x => $"ms-appx:///Assets/upload{x:d3}.ico")
            .Select(x => new BitmapImage(new Uri(x)))
            .ToArray();
    }

    protected override BitmapImage[] DownloadIcons()
    {
        return Enumerable.Range(1, 17)
            .Select(x => $"ms-appx:///Assets/download{x:d3}.ico")
            .Select(x => new BitmapImage(new Uri(x)))
            .ToArray();
    }
}
