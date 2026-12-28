using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Server.Core.Services;

// One ledger per server. Keys are the private data directories, never client-supplied names.
// The gate covers the committed balance read and the reservation, not the stream or validation.
internal sealed class UploadReservations
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(string User, string Directory), long> _bytes = [];
    private readonly Dictionary<string, long> _users = [];
    private long _total;

    // Under the gate, invalidate request-local snapshots whenever committed usage or limits change.
    internal long BalanceVersion { get; private set; }
    internal void InvalidateBalance() => BalanceVersion++;

    internal async Task<IDisposable> EnterAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        return new ScopeGuard(() => _gate.Release());
    }

    internal IDisposable Enter()
    {
        _gate.Wait();
        return new ScopeGuard(() => _gate.Release());
    }

    internal long UserBytes(string userId) => _users.GetValueOrDefault(userId);
    internal long TotalBytes => _total;
    internal long Reserved(string userId, string directory) => _bytes.GetValueOrDefault((userId, directory));

    internal void Set(string userId, string directory, long bytes)
    {
        var delta = bytes - Reserved(userId, directory);
        if (bytes == 0)
            _bytes.Remove((userId, directory));
        else
            _bytes[(userId, directory)] = bytes;
        var userBytes = UserBytes(userId) + delta;
        if (userBytes == 0)
            _users.Remove(userId);
        else
            _users[userId] = userBytes;
        _total += delta;
    }

    internal void Forget(string userId)
    {
        if (!_users.ContainsKey(userId))
            return;

        foreach (var key in _bytes.Keys.Where(key => key.User == userId).ToArray())
            Set(userId, key.Directory, 0);
    }
}
