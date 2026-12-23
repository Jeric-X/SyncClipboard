using System.Security.Cryptography;
using System.Text;

namespace SyncClipboard.Server.Core.CredentialChecker;

// A single successful Basic verification, owned by one credential version.
internal sealed class BasicPasswordCache : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock;
    private readonly long _created;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _fingerprint = new byte[HMACSHA256.HashSizeInBytes];
    private readonly Lock _gate = new();
    private ITimer? _timer;

    public BasicPasswordCache(string password, TimeProvider clock)
    {
        _clock = clock;
        ComputeFingerprint(password, _fingerprint);
        _created = clock.GetTimestamp();
        // Clear idle entries too, without retaining the request's execution context.
        using (ExecutionContext.SuppressFlow())
            _timer = clock.CreateTimer(static state => ((BasicPasswordCache)state!).Dispose(),
                this, Lifetime, Timeout.InfiniteTimeSpan);
    }

    public bool IsActive => Volatile.Read(ref _timer) is not null && _clock.GetElapsedTime(_created) < Lifetime;

    public bool Matches(string password)
    {
        lock (_gate)
        {
            if (!IsActive)
                return false;

            Span<byte> candidate = stackalloc byte[HMACSHA256.HashSizeInBytes];
            ComputeFingerprint(password, candidate);
            return CryptographicOperations.FixedTimeEquals(_fingerprint, candidate);
        }
    }

    private void ComputeFingerprint(string password, Span<byte> destination)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            HMACSHA256.HashData(_key, bytes, destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            CryptographicOperations.ZeroMemory(_key);
            CryptographicOperations.ZeroMemory(_fingerprint);
        }
    }
}
