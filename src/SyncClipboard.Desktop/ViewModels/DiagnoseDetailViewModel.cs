using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageMagick;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Desktop.ClipboardAva.ClipboardReader;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.ViewModels;

internal partial class DiagnoseDetailViewModel : ObservableObject, IDisposable
{
    private readonly ClipboardReaderSelector Clipboard;
    private CancellationTokenSource? _initCts;

    public DiagnoseDetailViewModel() : this(App.Current.Services.GetRequiredService<ClipboardReaderSelector>())
    {
    }

    internal DiagnoseDetailViewModel(ClipboardReaderSelector clipboard)
    {
        Clipboard = clipboard;
    }

    [ObservableProperty]
    private bool isImage;
    [ObservableProperty]
    private bool isText;
    [ObservableProperty]
    private bool isString;
    [ObservableProperty]
    private bool isNumber;

    [ObservableProperty]
    private string? csharpString;
    [ObservableProperty]
    private string? ansi;
    [ObservableProperty]
    private string? utf8;
    [ObservableProperty]
    private string? utf16;
    [ObservableProperty]
    private string? utf32;
    [ObservableProperty]
    private uint? uint_32;
    [ObservableProperty]
    private int? int_32;
    [ObservableProperty]
    private Bitmap? bitmap;
    //[ObservableProperty]
    //private string? unicode;
    //[ObservableProperty]
    //private string? unicode;

    partial void OnBitmapChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        if (!ReferenceEquals(oldValue, newValue))
        {
            oldValue?.Dispose();
        }
    }

    public void Dispose()
    {
        CancelPendingInit();
        Clear();
    }

    private void CancelPendingInit()
    {
        var cts = Interlocked.Exchange(ref _initCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private void Clear()
    {
        IsImage = false;
        IsString = false;
        IsText = false;
        IsNumber = false;
        CsharpString = null;
        Ansi = null;
        Utf8 = null;
        Utf16 = null;
        Utf32 = null;
        Bitmap = null;
    }

    public async Task Init(string formatAndCSType)
    {
        CancelPendingInit();
        Clear();

        var cts = new CancellationTokenSource();
        _initCts = cts;
        var token = cts.Token;
        object? clipboard = null;
        var bitmapAssigned = false;

        try
        {
            var type = formatAndCSType.Split(Environment.NewLine)[0];
            clipboard = await Clipboard.GetDataAsync(type!, CancellationToken.None);
            token.ThrowIfCancellationRequested();

            if (clipboard is string str)
            {
                IsString = true;
                CsharpString = str;
            }

            if (clipboard is int intValue)
            {
                IsNumber = true;
                Int_32 = intValue;
                Uint_32 = unchecked((uint)intValue);
            }
            else if (clipboard is uint uintValue)
            {
                IsNumber = true;
                Int_32 = unchecked((int)uintValue);
                Uint_32 = uintValue;
            }

            bitmapAssigned = await ProcessImageBytes(clipboard, token);
            if (IsImage is not true)
            {
                ProcessStringBytes(clipboard);
            }
        }
        catch
        {
        }
        finally
        {
            if (!bitmapAssigned && clipboard is Bitmap undisposedBitmap)
            {
                undisposedBitmap.Dispose();
            }

            if (Interlocked.CompareExchange(ref _initCts, null, cts) == cts)
            {
                cts.Dispose();
            }
        }
    }

    private async Task<bool> ProcessImageBytes(object? clipboard, CancellationToken token)
    {
        if (clipboard is Bitmap bitmap)
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }

            IsImage = true;
            Bitmap = bitmap;
            return true;
        }

        if (clipboard is byte[] bytes)
        {
            try
            {
                using MagickImage image = new(bytes);
                var path = Path.Combine(Core.Commons.Env.TemplateFileFolder, "diagnose.bmp");
                await image.WriteAsync(path, MagickFormat.Bmp, token);
                token.ThrowIfCancellationRequested();
                Bitmap = new Bitmap(path);
                IsImage = true;
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine(ex.Message);
            }
        }

        return false;
    }

    private void ProcessStringBytes(object? clipboard)
    {
        if (clipboard is byte[] bytes)
        {
            IsText = true;
            Ansi = AdjustString(Encoding.ASCII.GetString(bytes));
            Utf8 = AdjustString(Encoding.UTF8.GetString(bytes));
            Utf16 = AdjustString(Encoding.Unicode.GetString(bytes));
            Utf32 = AdjustString(Encoding.UTF32.GetString(bytes));
            try
            {
                Int_32 = BitConverter.ToInt32(bytes);
                Uint_32 = BitConverter.ToUInt32(bytes);
            }
            catch { }
        }
    }

    private static string AdjustString(string str)
    {
        int maxLength = 2000;
        return str.Length <= maxLength ? str : str[..maxLength];
    }
}
