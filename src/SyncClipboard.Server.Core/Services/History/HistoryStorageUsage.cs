using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Server.Core.Services.History;

internal sealed class HistoryStorageUsage(ServerDbContext db, IProfileEnv env, ILogger? logger)
{
    private string PendingChange(string userId) => Path.Combine(env.GetUserDir(userId), ".history-usage-pending");

    // Called after directory migration and owner creation, before accepting requests.
    public void Initialize(CancellationToken token)
    {
        var users = db.Users.Select(u => new { u.UserId, u.HistoryBytes }).ToList();
        foreach (var user in users)
        {
            token.ThrowIfCancellationRequested();
            var pending = PendingChange(user.UserId);
            if (user.HistoryBytes.HasValue && !File.Exists(pending))
                continue;

            var bytes = Measure(env.GetUserHistoryDir(user.UserId), token);
            if (bytes.HasValue)
            {
                db.Users.Where(u => u.UserId == user.UserId).ExecuteUpdate(update => update.SetProperty(u => u.HistoryBytes, bytes));
                if (File.Exists(pending))
                    File.Delete(pending);
            }
        }
    }

    public async Task<long> GetInstanceBytesAsync(CancellationToken token)
    {
        var totals = await db.Users.Select(u => u.HistoryBytes).ToListAsync(token);
        return totals.Sum(bytes => bytes ?? throw new IOException("History usage is unavailable."));
    }

    // HistoryService serializes file changes. Readers can keep using the last committed total.
    // A marker outside history survives an interruption without being counted as user data.
    public IDisposable? Track(string userId, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var user = db.Users.Where(u => u.UserId == userId);
        var total = user.Select(u => u.HistoryBytes).SingleOrDefault();
        if (total is null)
            return null;

        var pending = PendingChange(userId);
        if (File.Exists(pending))
            return null;

        var before = Measure(directory, token);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(env.GetUserDir(userId));
        File.Open(pending, FileMode.CreateNew, FileAccess.Write).Dispose();
        return new ScopeGuard(() =>
        {
            // Failed or cancelled operations can still leave files or partially remove them.
            var after = Measure(directory, CancellationToken.None);
            if (before is null || after is null || total < before)
                return;

            var bytes = checked(total - before + after);
            if (bytes != total)
                user.ExecuteUpdate(update => update.SetProperty(u => u.HistoryBytes, bytes));
            File.Delete(pending);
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
