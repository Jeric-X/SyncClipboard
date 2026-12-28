using Avalonia;
using Avalonia.Labs.AnimatedImage;
using Avalonia.Media.Imaging;
using SkiaSharp;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities.Images;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.Utilities;

internal static class PreviewImageProvider
{
    internal static PreviewImageCache<PreviewImageKey, DecodedImage> CreateCache(ConfigManager? config)
    {
        var dimensions = new PreviewImageMetadataCache<PixelSize>();
        var limiter = new PreviewImageLoadLimiter();
        config?.GetAndListenConfig<PerformanceConfig>(value => limiter.SetLimit(Math.Max(1, value.HistoryImageLoadConcurrency)));
        var cache = new PreviewImageCache<PreviewImageKey, DecodedImage>(0, async (key, token) =>
        {
            var image = await LoadAsync(key.Path, DecodeOptions.FromKey(key, dimensions.Get(key)), limiter, token);
            dimensions.Set(key, image.Dimensions);
            return image;
        }, Measure, image => image.Source?.Dispose());
        if (config is not null)
            cache.FollowPerformanceConfiguration(config);
        return cache;
    }

    internal static PreviewImageCache<PreviewImageKey, DecodedImage> CreateUncached(
        Func<PreviewImageKey, CancellationToken, Task<DecodedImage>> load) =>
        new(0, load, Measure, image => image.Source?.Dispose());

    private static long Measure(DecodedImage image) => image.Source is { } source
        ? (long)source.Frames[0].PixelSize.Width * source.Frames[0].PixelSize.Height * 4 * source.FrameCount : 256;

    private static async Task<DecodedImage> LoadAsync(string path, DecodeOptions options, PreviewImageLoadLimiter limiter, CancellationToken token)
    {
        using var permit = await limiter.AcquireAsync(token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            return Decode(path, options, token: token);
        }, token).ConfigureAwait(false);
    }

    internal static DecodedImage Decode(string path, DecodeOptions options, Func<Stream, PixelSize?>? readHeader = null,
        CancellationToken token = default)
    {
        using var stream = File.OpenRead(path);
        var (size, animated) = ReadMetadata(stream, options, readHeader);
        var (displaySize, pixelSize) = GetSizes(size, options);
        if (options.SizeOnly)
            return new DecodedImage(null, displaySize, size);

        stream.Position = 0;
        if (animated)
            return new DecodedImage(LoadAnimation(stream, token), displaySize, size);

        var bitmap = (double)size.Width * pixelSize.Height >= (double)size.Height * pixelSize.Width
            ? Bitmap.DecodeToWidth(stream, pixelSize.Width)
            : Bitmap.DecodeToHeight(stream, pixelSize.Height);
        return new DecodedImage(IAnimatedBitmap.Load([bitmap], [0]), displaySize, size);
    }

    private static (PixelSize Size, bool Animated) ReadMetadata(Stream stream, DecodeOptions options,
        Func<Stream, PixelSize?>? readHeader)
    {
        var dimensions = options.Dimensions ?? readHeader?.Invoke(stream);
        var animated = false;
        if (dimensions is null || !options.SizeOnly)
        {
            stream.Position = 0;
            using var managedStream = new SKManagedStream(stream, false);
            using var codec = SKCodec.Create(managedStream);
            if (codec is not null)
            {
                dimensions ??= new PixelSize(codec.Info.Width, codec.Info.Height);
                animated = !options.SizeOnly && codec.FrameCount > 1;
            }
        }

        if (dimensions is not { Width: > 0, Height: > 0 } size)
            throw new InvalidDataException("Image dimensions are unavailable.");

        return (size, animated);
    }

    private static IAnimatedBitmap LoadAnimation(Stream stream, CancellationToken token)
    {
        var animation = IAnimatedBitmap.Load(stream, disposeStream: false);
        try
        {
            using var cancellation = token.Register(animation.Dispose);
            animation.Init();
            token.ThrowIfCancellationRequested();
            if (!animation.IsInitialized)
                throw new InvalidDataException("Could not load animated preview.");

            return animation;
        }
        catch
        {
            animation.Dispose();
            throw;
        }
    }

    internal static (Size DisplaySize, PixelSize PixelSize) GetSizes(PixelSize size, DecodeOptions options)
    {
        var widthRatio = options.Bounds.Width / size.Width;
        var heightRatio = options.Bounds.Height / size.Height;
        var displayRatio = Math.Min(1, Math.Min(widthRatio, heightRatio));
        var displaySize = new Size(size.Width * displayRatio, size.Height * displayRatio);
        if (options.IsThumbnail)
        {
            // UniformToFill crops the long edge. Preserve enough pixels on the other axis, even for narrow screenshots.
            var fill = Math.Max(widthRatio, heightRatio) * options.Scale;
            var edgeLimit = (double)options.MaxPixelWidth / Math.Max(size.Width, size.Height);
            // Visible tiles cannot be evicted. Keep each static thumbnail near 5 MiB or less, including tall screenshots.
            const int maxPixels = 5 * 1024 * 1024 / 4;
            var areaLimit = Math.Sqrt((double)maxPixels / size.Width / size.Height);
            var ratio = Math.Min(Math.Min(1, fill), Math.Min(edgeLimit, areaLimit));
            return (displaySize, new PixelSize((int)Math.Ceiling(size.Width * ratio), (int)Math.Ceiling(size.Height * ratio)));
        }

        var pixelRatio = Math.Min(Math.Min(1, displayRatio * options.Scale), (double)options.MaxPixelWidth / size.Width);
        if (size.Width * pixelRatio < 1 || size.Height * pixelRatio < 1)
            throw new InvalidDataException("Scaled image dimensions are smaller than one pixel.");

        var pixelSize = new PixelSize((int)Math.Floor(size.Width * pixelRatio), (int)Math.Floor(size.Height * pixelRatio));
        return (displaySize, pixelSize);
    }

    internal readonly record struct DecodeOptions(Size Bounds, double Scale = 1, int MaxPixelWidth = int.MaxValue,
        bool SizeOnly = false, PixelSize? Dimensions = null, bool IsThumbnail = false)
    {
        public static DecodeOptions FromKey(PreviewImageKey key, PixelSize? dimensions) =>
            new(new Size(key.Width, key.Height), key.Scale, key.MaxPixelWidth, key.SizeOnly, dimensions, key.IsThumbnail);
    }
    internal sealed record DecodedImage(IAnimatedBitmap? Source, Size DisplaySize, PixelSize Dimensions);
}
