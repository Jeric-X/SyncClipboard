namespace SyncClipboard.Core.Utilities.Images;

public static class ThumbnailSize
{
    public static (int Width, int Height) Fill(double width, double height, double tileWidth, double tileHeight,
        double scale, int maxEdge)
    {
        // UniformToFill crops the long edge, so the short edge must cover its side of the tile.
        var fill = Math.Max(tileWidth / width, tileHeight / height) * scale;
        var edgeLimit = maxEdge / Math.Max(width, height);
        // Visible thumbnails cannot be evicted. Keep each static image near 5 MiB or less.
        const int maxPixels = 5 * 1024 * 1024 / 4;
        var areaLimit = Math.Sqrt(maxPixels / width / height);
        var ratio = Math.Min(Math.Min(1, fill), Math.Min(edgeLimit, areaLimit));
        return ((int)Math.Ceiling(width * ratio), (int)Math.Ceiling(height * ratio));
    }
}
