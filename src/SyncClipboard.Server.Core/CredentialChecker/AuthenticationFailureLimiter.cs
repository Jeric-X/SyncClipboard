using System.Net;

namespace SyncClipboard.Server.Core.CredentialChecker;

public sealed class AuthenticationFailureLimiter(TimeProvider clock)
{
    private const int MaxSources = 16_384;
    private const int ShortIpLimit = 120;
    private const int LongIpLimit = 300;
    private const int AccountLimit = 100;
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly long _start = clock.GetTimestamp();
    private readonly Dictionary<string, Failures> _sources = [];
    private readonly Dictionary<string, Failures> _accounts = [];
    private readonly Dictionary<string, object> _passwordVersions = [];
    private TimeSpan _nextCleanup = Window;
    private readonly Failures _overflow = new();
    private TimeSpan _nextEviction;

    private sealed class Failures
    {
        private readonly Queue<TimeSpan> _times = [];
        public TimeSpan BlockedUntil { get; private set; }
        public TimeSpan LastFailure { get; private set; }

        public void Record(TimeSpan now, bool isIp)
        {
            // Only the most recent threshold failures can affect any future threshold decision.
            var limit = isIp ? LongIpLimit : AccountLimit;
            while (_times.TryPeek(out var oldest) && (oldest <= now - Window || _times.Count >= limit))
                _times.Dequeue();
            _times.Enqueue(now);
            LastFailure = now;

            // Results from checks already in flight count, but cannot renew an active ban.
            if (now < BlockedUntil)
                return;

            if (_times.Count == limit || (isIp && _times.Count >= ShortIpLimit &&
                _times.ElementAt(_times.Count - ShortIpLimit) > now - Minute))
                BlockedUntil = now + Minute;
        }
    }

    // A connection without a usable address shares a separate bucket with other such connections.
    private static string SourceKey(IPAddress? address) => address?.ToString() ?? string.Empty;

    private TimeSpan Now()
    {
        var now = clock.GetElapsedTime(_start);
        if (now >= _nextCleanup)
        {
            RemoveExpired(_sources, now);
            RemoveExpired(_accounts, now);
            _nextCleanup = now + Minute;
        }
        return now;
    }

    private static void RemoveExpired(Dictionary<string, Failures> entries, TimeSpan now)
    {
        foreach (var (key, failures) in entries)
        {
            if (failures.LastFailure <= now - Window)
                entries.Remove(key);
        }
    }

    public void ClearAfterPasswordChange(string userId)
    {
        lock (_gate)
        {
            _accounts.Remove(userId);
            _passwordVersions.Remove(userId);
        }
    }

    // Check the source before looking up the account. Only pass a stored user ID, never a submitted login name.
    public TimeSpan GetRetryAfter(IPAddress? address, string? userId = null)
    {
        lock (_gate)
            return GetRetryAfter(SourceKey(address), userId, Now());
    }

    private TimeSpan GetRetryAfter(string key, string? userId, TimeSpan now)
    {
        var until = (_sources.GetValueOrDefault(key) ?? _overflow).BlockedUntil;
        if (userId is not null && _accounts.TryGetValue(userId, out var account) && account.BlockedUntil > until)
            until = account.BlockedUntil;
        return until > now ? until - now : TimeSpan.Zero;
    }

    // A null user ID means an unknown login. A null verification result means the attempt became invalid.
    public (bool? Verified, TimeSpan RetryAfter) Verify(IPAddress? address, string? userId,
        Func<bool?> verifyPassword)
    {
        var key = SourceKey(address);
        object? passwordVersion;
        lock (_gate)
        {
            var retryAfter = GetRetryAfter(key, userId, Now());
            if (retryAfter > TimeSpan.Zero)
                return (null, retryAfter);
            passwordVersion = GetOrCreatePasswordVersion(userId);
        }

        // Password verification can be expensive and must not serialize independent requests.
        bool? verified = userId is null ? false : verifyPassword();
        if (verified is null)
            return (null, TimeSpan.Zero);

        lock (_gate)
        {
            // A committed password change must not inherit results from the previous credentials.
            if (userId is not null && passwordVersion != _passwordVersions.GetValueOrDefault(userId))
                return (null, TimeSpan.Zero);

            if (!verified.Value)
                RecordFailure(key, userId);
        }
        return (verified, TimeSpan.Zero);
    }

    // Distinct lifetimes let us forget a deleted ID without accepting a late result after reuse.
    private object? GetOrCreatePasswordVersion(string? userId)
    {
        if (userId is null)
            return null;
        if (!_passwordVersions.TryGetValue(userId, out var version))
            _passwordVersions[userId] = version = new object();
        return version;
    }

    private void RecordFailure(string key, string? userId)
    {
        var now = Now();
        RecordSourceFailure(key, now);
        if (userId is null)
            return;

        if (!_accounts.TryGetValue(userId, out var account))
            _accounts[userId] = account = new Failures();
        account.Record(now, isIp: false);
    }

    private void RecordSourceFailure(string key, TimeSpan now)
    {
        if (!_sources.TryGetValue(key, out var source))
        {
            if (now < _overflow.BlockedUntil || (_sources.Count >= MaxSources && !MakeRoom(now)))
                source = _overflow;
            else
                _sources[key] = source = new Failures();
        }
        source.Record(now, isIp: true);
    }

    private bool MakeRoom(TimeSpan now)
    {
        // When every source is banned, share one overflow counter until the first ban can expire.
        if (now < _nextEviction)
            return false;

        var evict = _sources.Where(pair => pair.Value.BlockedUntil <= now)
            .OrderBy(pair => pair.Value.LastFailure).Take(MaxSources / 16).ToArray();
        if (evict.Length == 0)
        {
            _nextEviction = _sources.Values.Min(source => source.BlockedUntil);
            return false;
        }

        foreach (var pair in evict)
            _sources.Remove(pair.Key);
        return true;
    }
}
