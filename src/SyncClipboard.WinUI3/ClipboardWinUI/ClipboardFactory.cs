using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using WinRT;

namespace SyncClipboard.WinUI3.ClipboardWinUI;

internal partial class ClipboardFactory : ClipboardFactoryBase
{
    protected override ILogger Logger { get; set; }
    protected override IServiceProvider ServiceProvider { get; set; }

    private readonly IThreadDispatcher _dispatcher;
    private readonly Func<DataPackageView> _getContent;
    private const string LOG_TAG = nameof(ClipboardFactory);
    private const string HistoryPermissionFormat = "CanIncludeInClipboardHistory";
    private const string UploadPermissionFormat = "CanUploadToCloudClipboard";

    internal delegate Task FormatHandler(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk);
    private static readonly List<KeyValuePair<string, FormatHandler>> FormatHandlerlist =
    [
        new (StandardDataFormats.Text, HanleText),
        new ("PNG", HandlePng),
        new (StandardDataFormats.Bitmap, HanleBitmap),
        new ("DeviceIndependentBitmap", HanleDib),
        new (StandardDataFormats.Html, HanleHtml),
        new (StandardDataFormats.StorageItems, HanleFiles),
        new ("FileDrop", HanleFiles2),
        new ("Preferred DropEffect", HanleDropEffect),
        new ("Object Descriptor", HanleObjectDescriptor),
        new ("ExcludeClipboardContentFromMonitorProcessing", HandleExclueMonitorProcessing),
        new (HistoryPermissionFormat, HandleExclueHistory),
        new (UploadPermissionFormat, HandleExclueUpload),
    ];

    private static Task HandleExclueMonitorProcessing(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        meta.ExcludeForSync = true;
        meta.ExcludeForHistory = true;
        return Task.CompletedTask;
    }

    private static async Task<bool> HandleU32ToBool(DataPackageView ClipboardData, string format, CancellationToken ctk)
    {
        var res = await ClipboardData.GetDataAsync(format).AsTask().WaitAsync(ctk);
        using var stream = res.As<IRandomAccessStream>();
        var bytes = await RandomStreamToBytes(stream, ctk);
        UInt32 value = BitConverter.ToUInt32(bytes, 0);
        return value != 0;
    }

    private static async Task HandleExclueHistory(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        meta.ExcludeForHistory |= !await HandleU32ToBool(ClipboardData, HistoryPermissionFormat, ctk);
    }

    private static async Task HandleExclueUpload(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        meta.ExcludeForSync |= !await HandleU32ToBool(ClipboardData, UploadPermissionFormat, ctk);
    }

    private static async Task<byte[]> RandomStreamToBytes(IRandomAccessStream randomStream, CancellationToken ctk)
    {
        using var stream = randomStream.AsStreamForRead();
        using MemoryStream ms = new();
        await stream.CopyToAsync(ms, ctk);
        return ms.ToArray();
    }

    private static async Task HandlePng(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        if (meta.Image is not null)
            return;
        var res = await ClipboardData.GetDataAsync("PNG").AsTask().WaitAsync(ctk);
        using var stream = res.As<IRandomAccessStream>();
        meta.Image = await ClipboardImage.TryCreateImageAsync(await RandomStreamToBytes(stream, ctk), ctk);
    }

    private static async Task HanleBitmap(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        if (meta.Image is not null)
            return;
        var bitmapStrem = await ClipboardData.GetBitmapAsync().AsTask().WaitAsync(ctk);
        using var randomStream = await bitmapStrem.OpenReadAsync();
        meta.Image = await ClipboardImage.TryCreateImageAsync(await RandomStreamToBytes(randomStream, ctk), ctk);
    }

    private static async Task HanleDib(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        if (meta.Image is not null)
            return;
        var res = await ClipboardData.GetDataAsync("DeviceIndependentBitmap").AsTask().WaitAsync(ctk);
        using var stream = res.As<IRandomAccessStream>();
        meta.Image = await ClipboardImage.TryCreateImageAsync(await RandomStreamToBytes(stream, ctk), ctk);
    }

    private static async Task HanleDropEffect(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        var res = await ClipboardData.GetDataAsync("Preferred DropEffect").AsTask().WaitAsync(ctk);
        using IRandomAccessStream randomAccessStream = res.As<IRandomAccessStream>();
        meta.Effects = (DragDropEffects?)randomAccessStream.AsStreamForRead().ReadByte();
    }

    private async static Task HanleObjectDescriptor(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        var res = await ClipboardData.GetDataAsync("Object Descriptor").AsTask().WaitAsync(ctk);
        using IRandomAccessStream randomAccessStream = res.As<IRandomAccessStream>();
        using var stream = randomAccessStream.AsStreamForRead();
        using BinaryReader reader = new(stream);
        byte[] bytes = reader.ReadBytes(Marshal.SizeOf<OBJECTDESCRIPTOR>());

        GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        OBJECTDESCRIPTOR? descriptor = Marshal.PtrToStructure<OBJECTDESCRIPTOR>(handle.AddrOfPinnedObject());
        handle.Free();

        if (descriptor.HasValue is false)
            return;

        stream.Seek(0, SeekOrigin.Begin);
        bytes = reader.ReadBytes((int)descriptor.Value.cbSize);

        var typeName = Encoding.Unicode.GetString(bytes[Index.FromStart((int)descriptor.Value.dwFullUserTypeName)..]);
        meta.OriginalType = typeName.Split('\0')[0];
    }

    private static async Task HanleFiles(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
    {
        IReadOnlyList<IStorageItem> list = await ClipboardData.GetStorageItemsAsync().AsTask().WaitAsync(ctk);
        meta.Files = list
            .Select(storageItem => storageItem.Path)
            .Where(path => !string.IsNullOrEmpty(path) && (Directory.Exists(path) || File.Exists(path)))
            .ToArray();
    }

    // https://learn.microsoft.com/en-us/windows/win32/shell/clipboard#cf_hdrop
    private static async Task HanleFiles2(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken _)
    {
        var res = await ClipboardData.GetDataAsync("FileDrop");
        using IRandomAccessStream randomAccessStream = res.As<IRandomAccessStream>();
        using var stream = randomAccessStream.AsStreamForRead();
        using MemoryStream ms = new();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        var str = Encoding.Unicode.GetString(bytes);
        var files = str.Split('\0').Where(file => !string.IsNullOrEmpty(file) && (Directory.Exists(file) || File.Exists(file))).ToArray();

        if (meta.Files?.Length > files.Length)
            return;
        meta.Files = files;
    }

    private static async Task HanleHtml(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
        => meta.Html = await ClipboardData.GetHtmlFormatAsync().AsTask().WaitAsync(ctk);

    private static async Task HanleText(DataPackageView ClipboardData, ClipboardMetaInfomation meta, CancellationToken ctk)
        => meta.Text = await ClipboardData.GetTextAsync().AsTask().WaitAsync(ctk);

    public ClipboardFactory(IServiceProvider serviceProvider) : this(serviceProvider, Clipboard.GetContent)
    {
    }

    internal ClipboardFactory(IServiceProvider serviceProvider, Func<DataPackageView> getContent)
    {
        _getContent = getContent;
        ServiceProvider = serviceProvider;
        Logger = ServiceProvider.GetRequiredService<ILogger>();
        _dispatcher = ServiceProvider.GetRequiredService<IThreadDispatcher>();
    }

    public override Task<ClipboardMetaInfomation> GetMetaInfomation(CancellationToken ctk)
        => GetMetaInfomation(waitForFormats: true, ctk);

    protected override async Task<ClipboardMetaInfomation> GetMetaInfomation(bool waitForFormats, CancellationToken ctk)
        => (await ReadClipboardAsync(default, waitForFormats, ctk))!;

    public override Task<ClipboardMetaInfomation?> GetMetaInfomation(ClipboardChangeToken changeToken, CancellationToken ctk)
        => ReadClipboardAsync(changeToken, waitForFormats: true, ctk);

    private async Task<ClipboardMetaInfomation?> ReadClipboardAsync(
        ClipboardChangeToken changeToken, bool waitForFormats, CancellationToken ctk)
    {
        using var nativeClipboardAccessGuard = await NativeClipboardAccess.AcquireAsync(ctk);
        return await _dispatcher.RunOnMainThreadAsync(() => GetMetaInfomationCurrentThread(changeToken, waitForFormats, ctk));
    }

    private async Task<ClipboardMetaInfomation?> GetMetaInfomationCurrentThread(
        ClipboardChangeToken changeToken, bool waitForFormats, CancellationToken ctk)
    {
        ClipboardMetaInfomation meta = new();
        DataPackageView ClipboardData = _getContent();
        if (ClipboardData is null)
        {
            return meta;
        }

        // Snapshot the WinRT collection before awaiting: the source can disconnect during image conversion.
        var formats = ClipboardData.AvailableFormats.ToHashSet(StringComparer.Ordinal);
        var formatWaitStart = Stopwatch.GetTimestamp();
        int formatRetryCount = 0;
        while (waitForFormats && formats.Count == 0 && Stopwatch.GetElapsedTime(formatWaitStart) < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(20, ctk);
            ClipboardData = _getContent();
            formats = ClipboardData.AvailableFormats.ToHashSet(StringComparer.Ordinal);
            formatRetryCount++;
        }
        if (formatRetryCount > 0)
            await Logger.WriteAsync(LOG_TAG, "retry times: " + formatRetryCount);

        if (formats.Count == 0)
        {
            await Logger.WriteAsync(LOG_TAG, "ClipboardData.AvailableFormats.Count is 0");
            meta.Text = "";
            return meta;
        }

        foreach (var handler in FormatHandlerlist)
        {
            if (!formats.Contains(handler.Key))
                continue;
            if (!await ReadFormatWithRetryAsync(handler.Value, ClipboardData, meta, changeToken, ctk))
                return null;
        }

        SetClipboardOwner(meta);
        // An unreadable permission flag looks the same as an explicit allowance after format retries.
        bool logDetails = !formats.Contains(HistoryPermissionFormat) && !formats.Contains(UploadPermissionFormat) &&
            Config.GetConfig<ProgramConfig>().DiagnoseMode;
        await Logger.WriteAsync(LOG_TAG, $"Read clipboard: {meta.ToLogString(logDetails)}");
        return meta;
    }

    // False abandons the entire read; ordinary format failures still allow other formats to be read.
    internal async Task<bool> ReadFormatWithRetryAsync(
        FormatHandler handler, DataPackageView clipboardData, ClipboardMetaInfomation meta,
        ClipboardChangeToken changeToken, CancellationToken token)
    {
        const int rpcServerUnavailable = unchecked((int)0x800706BA);
        const int rpcCallFailed = unchecked((int)0x800706BE);
        const int rpcDisconnected = unchecked((int)0x80010108);
        const int maxAttempts = 3;
        for (int i = 0; i < maxAttempts; i++)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await handler.Invoke(clipboardData, meta, token);
                return true;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                bool rpcFailure = ex is COMException { HResult: rpcServerUnavailable or rpcCallFailed or rpcDisconnected };
                if (rpcFailure && changeToken.IsSuperseded)
                    return false;

                await Logger.WriteAsync(LOG_TAG, $"{handler.Method.Name} failed: {ex.GetType().Name} (0x{ex.HResult:X8})");
                if (i < maxAttempts - 1)
                    await Task.Delay(100, token);

                if (rpcFailure && changeToken.IsSuperseded)
                    return false;
            }
        }
        return true;
    }
}
