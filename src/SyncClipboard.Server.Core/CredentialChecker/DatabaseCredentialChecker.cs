using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace SyncClipboard.Server.Core.CredentialChecker;

public sealed class DatabaseCredentialChecker : ICredentialChecker
{
    private const int MaxWebSessions = 32;

    private sealed record WebSession(string Id, DateTimeOffset ExpiresUtc);

    private sealed class CredentialVersion(string userName, string passwordHash, bool passwordChangeRequired)
    {
        public string UserName { get; } = userName;
        public string PasswordHash { get; } = passwordHash;
        public bool PasswordChangeRequired { get; } = passwordChangeRequired;
        public List<WebSession> WebSessions { get; } = [];
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Revoked { get; } = new();
    }

    private const int Iterations = 100_000;
    private static readonly PasswordHasher<string> Hasher = new(Options.Create(new PasswordHasherOptions
    {
        IterationCount = Iterations
    }));
    private readonly string _userId;
    private readonly Lock _gate = new();
    private volatile CredentialVersion _current;

    internal DatabaseCredentialChecker(UserEntity owner)
    {
        if (!ValidName(owner.UserName) || !ValidHash(owner.PasswordHash))
            throw new InvalidDataException("Invalid server account. Repair or restore server.db.");

        _userId = owner.UserId;
        _current = new(owner.UserName, owner.PasswordHash, owner.PasswordChangeRequired);
    }

    public bool PasswordChangeRequired => _current.PasswordChangeRequired;

    public bool Check(string name, string password) => Authenticate(name, password) is not null;

    internal string? Authenticate(string name, string password)
    {
        var version = _current;
        return name == version.UserName &&
            Hasher.VerifyHashedPassword(name, version.PasswordHash, password) != PasswordVerificationResult.Failed &&
            version == _current ? version.Id : null;
    }

    internal CancellationToken GetCredentialRevocation(string? versionId)
    {
        var version = _current;
        return version.Id == versionId ? version.Revoked.Token : new CancellationToken(canceled: true);
    }

    internal string? StartWebSession(string versionId, string? previousId, DateTimeOffset now, DateTimeOffset expiresUtc)
    {
        lock (_gate)
        {
            if (_current.Id != versionId)
                return null;

            // Each credential version owns its logins, in creation order. Basic requests never take a slot.
            var sessions = _current.WebSessions;
            sessions.RemoveAll(s => s.ExpiresUtc <= now || s.Id == previousId);
            if (sessions.Count >= MaxWebSessions)
                sessions.RemoveAt(0);

            var session = new WebSession(Guid.NewGuid().ToString("N"), expiresUtc);
            sessions.Add(session);
            return session.Id;
        }
    }

    internal bool IsWebSessionActive(string? sessionId, DateTimeOffset now)
    {
        lock (_gate)
            return _current.WebSessions.Exists(s => s.Id == sessionId && s.ExpiresUtc > now);
    }

    internal void EndWebSession(string sessionId)
    {
        lock (_gate)
            _current.WebSessions.RemoveAll(s => s.Id == sessionId);
    }

    internal bool ChangePassword(ServerDbContext db, string? versionId, string currentPassword, string newPassword,
        string? webSessionId = null)
    {
        var version = _current;
        var name = version.UserName;
        if (versionId != version.Id || !Check(name, currentPassword))
            return false;

        // Leave room for Base64 expansion and other headers in subsequent Basic requests.
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword == currentPassword ||
            Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(newPassword) > 16 * 1024)
            throw new ArgumentException("Choose a different, non-blank password that fits in the Basic header.");

        var updated = new CredentialVersion(name, Hasher.HashPassword(name, newPassword), passwordChangeRequired: false);
        lock (_gate)
        {
            if (_current != version || (webSessionId != null && !version.WebSessions.Exists(s => s.Id == webSessionId)))
                return false;

            // A single SQLite statement commits both fields before the active version changes.
            var changed = db.Users
                .Where(user => user.UserId == _userId && user.PasswordHash == version.PasswordHash)
                .ExecuteUpdate(setters => setters
                    .SetProperty(user => user.PasswordHash, updated.PasswordHash)
                    .SetProperty(user => user.PasswordChangeRequired, false));
            if (changed != 1)
                return false;

            _current = updated;
        }
        version.Revoked.Cancel();
        return true;
    }

    internal static string HashInitialPassword([NotNull] string? name, string? password)
    {
        if (!ValidName(name) || string.IsNullOrWhiteSpace(password))
            throw new InvalidDataException(
                "Check SYNCCLIPBOARD_USERNAME (non-blank, without ':') and SYNCCLIPBOARD_PASSWORD (non-blank).");

        return Hasher.HashPassword(name, password);
    }

    private static bool ValidName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Contains(':');

    private static bool ValidHash(string? hash)
    {
        // Identity V3 stores a 13-byte header followed by a 16-byte salt and 32-byte subkey.
        Span<byte> bytes = stackalloc byte[13 + 16 + 32];
        return Convert.TryFromBase64String(hash ?? "", bytes, out var length) && length == bytes.Length
            && bytes[0] == 1
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[1..]) == (uint)KeyDerivationPrf.HMACSHA512
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[5..]) == Iterations
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[9..]) == 16;
    }
}
