using Avalonia.Input;
using Avalonia.Media.Imaging;
using ImageMagick;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.ClipboardAva;

internal class ImageClipboardSetter(ILogger logger) : FileClipboardSetter, IClipboardSetter<SyncClipboard.Shared.Profiles.ImageProfile>
{
    private readonly ILogger _logger = logger;
    private const string LOG_TAG = nameof(ImageClipboardSetter);

    public override async Task FillPackage(object package, ClipboardMetaInfomation metaInfomation)
    {
        if (metaInfomation.Files is null || metaInfomation.Files.Length == 0)
        {
            throw new ArgumentException("Not Contain Image.");
        }

        if (package is not DataTransfer dataTransfer)
        {
            return;
        }

        string imagePath = metaInfomation.Files[0];
        var item = new DataTransferItem();

        // 先将条目交给数据包管理；后续填入的资源归数据包所有，填充失败时由数据包统一释放。
        dataTransfer.Add(item);
        await FillFileItem(item, imagePath);
        FillItemImageFormats(item, imagePath);
    }

    private void FillItemImageFormats(DataTransferItem item, string imagePath)
    {
        try
        {
            // 此 Bitmap 的所有权归数据包，不再使用时由数据包释放。
            var bitmap = new Bitmap(imagePath);
            item.Set(DataFormat.Bitmap, bitmap);
        }
        catch (Exception ex)
        {
            _ = _logger.WriteAsync(LOG_TAG, $"Failed to load image: {_logger.Redact(imagePath)}, {_logger.Redact(ex, imagePath)}");
        }

        if (OperatingSystem.IsLinux())
        {
            string clipboardHtml = ClipboardImageBuilder.GetClipboardHtml(imagePath);
            FillLinuxFileItem(item, [imagePath]);
            SetPlatformImageFormats(item, imagePath, LinuxImageFormat);
            item.Set(DataFormat.CreateBytesPlatformFormat(Format.TextHtml), System.Text.Encoding.UTF8.GetBytes(clipboardHtml));
        }
        else if (OperatingSystem.IsWindows())
        {
            string clipboardHtml = ClipboardImageBuilder.GetClipboardHtml(imagePath);
            item.Set(DataFormat.CreateBytesPlatformFormat("HTML Format"), System.Text.Encoding.UTF8.GetBytes(clipboardHtml));
        }

        string clipboardQq = ClipboardImageBuilder.GetClipboardQQFormat(imagePath);
        item.Set(DataFormat.CreateBytesPlatformFormat("QQ_Unicode_RichEdit_Format"), System.Text.Encoding.UTF8.GetBytes(clipboardQq));
    }

    [SupportedOSPlatform("linux")]
    private static readonly Dictionary<string, MagickFormat> LinuxImageFormat = new Dictionary<string, MagickFormat>
    {
        [Format.ImagePng] = MagickFormat.Png,
        [Format.ImageJpeg] = MagickFormat.Jpeg,
        [Format.ImageBmp] = MagickFormat.Bmp,
    };

    private static void SetPlatformImageFormats(DataTransferItem item, string path, Dictionary<string, MagickFormat> mapper)
    {
        using var magickImage = new MagickImage(path);

        foreach (var imageType in mapper)
        {
            using var stream = new MemoryStream();
            magickImage.Write(stream, imageType.Value);
            item.Set(DataFormat.CreateBytesPlatformFormat(imageType.Key), stream.ToArray());
        }
    }
}
