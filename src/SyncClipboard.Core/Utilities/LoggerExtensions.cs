using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;

namespace SyncClipboard.Core.Utilities;

public static class LoggerExtensions
{
    private const string Redacted = "[redacted]";

    public static string Redact(this ILogger logger, ClipboardMetaInfomation meta)
    {
        if (meta.ExcludeForSync == true || meta.ExcludeForHistory == true)
            return meta.ToString();

        var firstFile = meta._files?.FirstOrDefault();
        if (!logger.LogClipboardContent)
            return firstFile is null ? meta.ToString() : $"{meta} FirstFile={MaskPath(firstFile)}";

        return $"{meta} Text={Preview(meta.Text)} Html={Preview(meta.Html)} FirstFile={Preview(firstFile)}";
    }

    public static string Redact(this ILogger logger, string path) =>
        logger.LogClipboardContent ? path : MaskPath(path);

    public static string Redact(this ILogger logger, Exception error, string? path = null)
    {
        if (logger.LogClipboardContent && !string.IsNullOrEmpty(path))
            return error.Message;

        // Without a known path we cannot distinguish excluded files or individual archive entries.
        if (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            return $"{error.GetType().Name} (0x{error.HResult:X8})";

        return string.IsNullOrEmpty(path) ? error.Message : error.Message.Replace(path, MaskPath(path));
    }

    internal static string MaskPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return Redacted;

        try
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            if (parent is not null && FileSystem.IsWithin(parent, Env.AppDataDirectory))
                return Path.Combine(parent, Redacted);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // An invalid clipboard path must not prevent logging or expose the original input.
        }
        return Redacted;
    }

    private static string? Preview(string? value) =>
        (value is { Length: > 100 } ? value[..100] + "..." : value)?.ReplaceLineEndings(" ");
}
