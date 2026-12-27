namespace SyncClipboard.Server.Core.Services.History;

internal static class HistoryDirectoryScanner
{
    // Only legacy statistics may report a partial scan. Never persist a partial total.
    public static long? Measure(string path, ILogger? logger, CancellationToken token, bool bestEffort = false)
    {
        token.ThrowIfCancellationRequested();
        long bytes = 0;
        try
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                return 0;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                return 0;

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = bestEffort
            };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                token.ThrowIfCancellationRequested();
                bytes = checked(bytes + file.Length);
            }
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The exception message may include a path as well.
            logger?.LogWarning("Cannot measure history directory. {ExceptionType} HResult={HResult:X8} bestEffort={BestEffort}",
                ex.GetType().Name, ex.HResult, bestEffort);
            return bestEffort ? bytes : null;
        }
    }
}
