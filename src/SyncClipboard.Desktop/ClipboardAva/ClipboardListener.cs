using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.ClipboardAva;

internal class ClipboardListener(
    IClipboardFactory clipboardFactory,
    IClipboardFingerprintProvider fingerprintProvider,
    ILogger logger,
    ConfigManager config) : ClipboardChangingListenerBase
{
    protected override IClipboardFactory ClipboardFactory { get; } = clipboardFactory;
    private readonly IClipboardFingerprintProvider _fingerprintProvider = fingerprintProvider;
    private readonly ILogger _logger = logger;

    private Timer? _timer;
    private MetaChanged? _action;
    private ClipboardMetaInfomation? _meta;

    private int? _lastFingerprint;

    private readonly SemaphoreSlim _tickSemaphore = new(1, 1);
    private CancellationTokenSource? _cts;

    protected override void RegistSystemEvent(MetaChanged action)
    {
        _action = action;
        _timer = new Timer(InvokeTick, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    protected override void UnRegistSystemEvent(MetaChanged action)
    {
        _timer?.Dispose();
        _timer = null;

        _action = null;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    internal void TriggerClipboardChangedEvent()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        InvokeTick(null);
    }

    private async void InvokeTick(object? _)
    {
        if (_tickSemaphore.Wait(0) is false)
        {
            return;
        }

        try
        {
            _cts?.Dispose();
            _cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var token = _cts.Token;
            var currentFingerprint = await _fingerprintProvider.GetClipboardFingerprint(token);

            if (currentFingerprint is not null && currentFingerprint == _lastFingerprint)
            {
                return;
            }

            var meta = await ((ClipboardFactory)ClipboardFactory).GetMetaInfomation(currentFingerprint, token);
            if (!meta.Empty())
            {
                _lastFingerprint = currentFingerprint;
            }
            if (meta == _meta)
            {
                return;
            }

            _meta = meta;
            if (_meta is not null)
            {
                ClipboardFactory.SetClipboardOwner(_meta);
                _ = Task.Run(() => _action?.Invoke(meta));
                var logDetails = await CanLogDetailsAsync(currentFingerprint, token);
                _ = _logger.WriteAsync($"Clipboard changed to {meta.ToLogString(logDetails)}");
            }
        }
        catch { }
        finally
        {
            _tickSemaphore.Release();
        }
    }

    private async Task<bool> CanLogDetailsAsync(int? fingerprint, CancellationToken token)
    {
        // Only the macOS reader currently handles clipboard exclusion flags in Avalonia.
        if (!OperatingSystem.IsMacOS() || fingerprint is null || !config.GetConfig<ProgramConfig>().DiagnoseMode)
            return false;

        // Formats and data are fetched in separate reads. Only log details from the same pasteboard item.
        return fingerprint == await _fingerprintProvider.GetClipboardFingerprint(token);
    }
}
