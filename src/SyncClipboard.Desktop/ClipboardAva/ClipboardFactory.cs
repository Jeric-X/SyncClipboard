using Avalonia.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Desktop.ClipboardAva.ClipboardReader;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.ClipboardAva;

internal partial class ClipboardFactory : ClipboardFactoryBase
{
    private const int MAX_RETRY_TIMES = 5;
    protected override ILogger Logger { get; set; }
    protected override IServiceProvider ServiceProvider { get; set; }

    private readonly ClipboardReaderSelector Clipboard;

    private const string LOG_TAG = nameof(ClipboardFactory);
    public ClipboardFactory(IServiceProvider serviceProvider)
    {
        ServiceProvider = serviceProvider;
        Logger = ServiceProvider.GetRequiredService<ILogger>();
        Clipboard = ServiceProvider.GetRequiredService<ClipboardReaderSelector>();
    }

    public override Task<ClipboardMetaInfomation> GetMetaInfomation(CancellationToken ctk)
    {
        return GetMetaInfomation(false, null, ctk);
    }

    public Task<ClipboardMetaInfomation> GetMetaInfomation(int? fingerprint, CancellationToken ctk)
    {
        return GetMetaInfomation(true, fingerprint, ctk);
    }

    private async Task<ClipboardMetaInfomation> GetMetaInfomation(bool hasFingerprint, int? fingerprint, CancellationToken ctk)
    {
        bool hasClipboard = false;

        for (int i = 0; i < MAX_RETRY_TIMES; i++)
        {
            await NativeClipboardAccess.Semaphore.WaitAsync(ctk);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var meta = await HandleWindowsClipboard(ctk);
                    return meta;
                }

                var formats = await Clipboard.GetFormatsAsync(ctk);
                if (formats is null)
                {
                    await Logger.WriteAsync(LOG_TAG, $"GetFormatsAsync() is null");
                }
                else
                {
                    hasClipboard = true;
                    if (OperatingSystem.IsLinux())
                    {
                        var meta = await HandleLinuxClipboard(formats, hasFingerprint, fingerprint, ctk);
                        return meta;
                    }
                    else if (OperatingSystem.IsMacOS())
                    {
                        var meta = await HandleMacosClipboard(formats, ctk);
                        return meta;
                    }
                }
            }
            catch (Exception ex) when (ctk.IsCancellationRequested is false)
            {
                await Logger.WriteAsync(LOG_TAG, $"Failed to read clipboard: {ex.GetType().Name}");
            }
            finally
            {
                NativeClipboardAccess.Semaphore.Release();
            }
            await Task.Delay(200, ctk);
        }

        if (hasClipboard is false)
        {
            await Logger.WriteAsync(LOG_TAG, $"Clipboard is empty");
            return new ClipboardMetaInfomation();
        }
        throw new Exception("Can't get clipboard data");
    }

    private async Task HandleFiles(ClipboardMetaInfomation meta, CancellationToken token)
    {
        var files = await Clipboard.GetFilesAsync(token);
        if (files is not null)
        {
            meta.Files = files?.Select(item => item.Path.LocalPath).ToArray();
        }
    }

    private async Task HandleBitmap(ClipboardMetaInfomation meta, CancellationToken token)
    {
        if (meta.Image is not null)
        {
            return;
        }

        using var bitmap = await Clipboard.GetBitmapAsync(token);
        if (bitmap is not null)
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            meta.Image = await ClipboardImage.TryCreateImageAsync(stream.ToArray(), token);
        }
    }
}
