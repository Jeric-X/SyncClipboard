using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace SyncClipboard.Server.Core.CredentialChecker;

internal enum CredentialChangeResult
{
    Unauthorized,
    IncorrectCurrentPassword,
    Success
}

public sealed class DatabaseCredentialChecker : ICredentialChecker
{
    private const int MaxWebSessions = 32;
    private const int MaxUserNameRunes = 64;

    // Leave room for Base64 expansion and other headers in subsequent Basic requests.
    private const int MaxCredentialBytes = 16 * 1024;

    private sealed record WebSession(string Id, DateTimeOffset ExpiresUtc);

    private sealed class CredentialVersion(string userName, string passwordHash, bool passwordChangeRequired,
        bool allowSyncBeforePasswordChange = false)
    {
        public string UserName { get; } = userName;
        public string PasswordHash { get; } = passwordHash;
        public bool PasswordChangeRequired { get; } = passwordChangeRequired;
        public bool AllowSyncBeforePasswordChange { get; } = allowSyncBeforePasswordChange;
        public int MaxUserNameBytes { get; set; }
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
        _current = new(owner.UserName, owner.PasswordHash, owner.PasswordChangeRequired, owner.AllowSyncBeforePasswordChange);
    }

    public CancellationToken CredentialsChanged => _current.Revoked.Token;
    public bool PasswordChangeRequired => _current.PasswordChangeRequired;

    public bool Check(string name, string password) => Authenticate(name, password) is not null;

    internal string? Authenticate(string name, string password)
    {
        var version = _current;
        return name == version.UserName &&
            Hasher.VerifyHashedPassword(name, version.PasswordHash, password) != PasswordVerificationResult.Failed &&
            version == _current ? version.Id : null;
    }

    internal bool CanUseBasic(string? versionId, bool allowsLegacySync)
    {
        var version = _current;
        return version.Id == versionId &&
            (!version.PasswordChangeRequired || (allowsLegacySync && version.AllowSyncBeforePasswordChange));
    }

    internal CancellationToken GetCredentialRevocation(string? versionId)
    {
        var version = _current;
        return version.Id == versionId ? version.Revoked.Token : new CancellationToken(canceled: true);
    }

    internal string? StartWebSession(string versionId, string? previousId, DateTimeOffset now,
        DateTimeOffset expiresUtc, int passwordBytes)
    {
        lock (_gate)
        {
            if (_current.Id != versionId)
                return null;

            // A later rename supplies only the new name. Keep the remaining Basic header budget in memory.
            _current.MaxUserNameBytes = MaxCredentialBytes - passwordBytes;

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

    internal CredentialChangeResult ChangePassword(ServerDbContext db, string? versionId, string? webSessionId,
        string currentPassword, string newPassword, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var version = _current;
        var name = version.UserName;
        if (versionId != version.Id)
            return CredentialChangeResult.Unauthorized;
        if (!Check(name, currentPassword))
        {
            // A concurrent credential change can also make verification fail.
            lock (_gate)
                return _current == version && version.WebSessions.Exists(s => s.Id == webSessionId)
                    ? CredentialChangeResult.IncorrectCurrentPassword
                    : CredentialChangeResult.Unauthorized;
        }

        if (string.IsNullOrWhiteSpace(newPassword) || newPassword == currentPassword ||
            Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(newPassword) > MaxCredentialBytes)
            throw new ArgumentException("Choose a different, non-blank password that fits in the Basic header.");

        token.ThrowIfCancellationRequested();
        var updated = new CredentialVersion(name, Hasher.HashPassword(name, newPassword), passwordChangeRequired: false);
        return CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.PasswordHash, updated.PasswordHash)
            .SetProperty(user => user.PasswordChangeRequired, false)
            .SetProperty(user => user.AllowSyncBeforePasswordChange, false)), token);
    }

    internal CredentialChangeResult ChangeUserName(ServerDbContext db, string? versionId, string? webSessionId, string userName)
    {
        var version = _current;
        if (versionId != version.Id || version.PasswordChangeRequired)
            return CredentialChangeResult.Unauthorized;

        if (!ValidName(userName) || userName == version.UserName || userName.Any(char.IsControl) ||
            IsUserNameTooLong(userName) || Encoding.UTF8.GetByteCount(userName) > version.MaxUserNameBytes)
            throw new ArgumentException("Choose a different, valid username that fits in the Basic header.");

        var updated = new CredentialVersion(userName, version.PasswordHash, version.PasswordChangeRequired);
        try
        {
            return CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
                .SetProperty(user => user.UserName, userName)));
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == SQLitePCL.raw.SQLITE_CONSTRAINT_UNIQUE)
        {
            throw new ArgumentException("The username is already in use.", nameof(userName), ex);
        }
    }

    public (string UserName, string Password) ResetOwner(ServerDbContext db, CancellationToken expectedVersion)
    {
        CredentialVersion version;
        (string UserName, string Password, string Hash) reset;
        lock (_gate)
        {
            version = _current;
            if (version.Revoked.Token != expectedVersion)
                throw new InvalidOperationException("The server owner credentials have changed.");

            reset = ServerAccountInitializer.ResetOwner(db, (version.UserName, version.PasswordHash));
            _current = new(reset.UserName, reset.Hash, passwordChangeRequired: true);
        }
        Revoke(version);
        return (reset.UserName, reset.Password);
    }

    private CredentialChangeResult CommitChange(ServerDbContext db, CredentialVersion version, string? webSessionId,
        CredentialVersion updated, Func<IQueryable<UserEntity>, int> save, CancellationToken token = default)
    {
        lock (_gate)
        {
            if (_current != version || !version.WebSessions.Exists(s => s.Id == webSessionId))
                return CredentialChangeResult.Unauthorized;

            // Commit only the requested fields before switching credentials and revoking old connections.
            var owner = db.Users.Where(user => user.UserId == _userId &&
                user.UserName == version.UserName && user.PasswordHash == version.PasswordHash);
            token.ThrowIfCancellationRequested();
            if (save(owner) != 1)
                return CredentialChangeResult.Unauthorized;

            _current = updated;
        }
        Revoke(version);
        return CredentialChangeResult.Success;
    }

    private static void Revoke(CredentialVersion version)
    {
        try
        {
            version.Revoked.Cancel();
        }
        catch (AggregateException)
        {
            // All callbacks ran. A failed disconnect cannot roll back the committed credentials.
        }
    }

    internal static bool IsUserNameTooLong(string name) => name.EnumerateRunes().Count() > MaxUserNameRunes;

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
