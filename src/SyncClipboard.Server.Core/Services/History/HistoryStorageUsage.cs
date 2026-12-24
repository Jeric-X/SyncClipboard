using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Server.Core.Services.History;

internal sealed class HistoryStorageUsage(ServerDbContext db, IProfileEnv env, ILogger? logger)
{
    public long? MeasureUser(string userId, CancellationToken token) => Measure(env.GetUserHistoryDir(userId), token);

    // HistoryService serializes file changes. Readers can keep using the last committed total.
    public IDisposable? Track(string userId, string directory, CancellationToken token)
    {
        var before = Measure(directory, token);
        if (before is null)
            return null;

        return new ScopeGuard(() =>
        {
            // Cancellation can leave files in the history directory.
            var after = Measure(directory, CancellationToken.None);
            if (after is null || after == before)
                return;

            var delta = after.Value - before.Value;
            db.UserStorageQuotas.Where(q => q.UserId == userId)
                .ExecuteUpdate(update => update.SetProperty(q => q.UsedBytes, q => q.UsedBytes + delta));
        });
    }

    // The legacy statistics endpoint reports whatever it can read. Never persist a partial scan.
    public long Scan(string userId, CancellationToken token) =>
        Measure(env.GetUserHistoryDir(userId), token, bestEffort: true) ?? 0;

    private long? Measure(string path, CancellationToken token, bool bestEffort = false)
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
            logger?.LogWarning(ex, "Cannot measure history directory {Path}.", path);
            return bestEffort ? bytes : null;
        }
    }
}
