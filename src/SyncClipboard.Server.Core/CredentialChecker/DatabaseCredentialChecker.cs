using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;

namespace SyncClipboard.Server.Core.CredentialChecker;

internal enum CredentialChangeResult
{
    Unauthorized,
    Forbidden,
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

    private sealed class CredentialVersion(string userId, string userName, string passwordHash,
        bool passwordChangeRequired, bool allowSyncBeforePasswordChange = false)
    {
        public string UserId { get; } = userId;
        public bool IsOwner => UserId == HistoryService.HARD_CODED_USER_ID;
        public string UserName { get; } = userName;
        public string PasswordHash { get; } = passwordHash;
        public bool PasswordChangeRequired { get; } = passwordChangeRequired;
        public bool AllowSyncBeforePasswordChange { get; } = allowSyncBeforePasswordChange;
        public int MaxUserNameBytes { get; set; }
        public List<WebSession> WebSessions { get; } = [];
        public bool HasSession(string? sessionId, DateTimeOffset now) =>
            WebSessions.Exists(s => s.Id == sessionId && s.ExpiresUtc > now);

        public volatile BasicPasswordCache? BasicCache;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Revoked { get; } = new();
    }

    private static readonly PasswordHasher<string> Hasher = new(Options.Create(new PasswordHasherOptions
    {
        IterationCount = 100_000
    }));
    private readonly AuthenticationFailureLimiter _limiter;
    private readonly IPasswordHasher<string> _passwordHasher;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CredentialVersion> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CredentialVersion> _byName = new(StringComparer.Ordinal);

    internal DatabaseCredentialChecker(UserEntity owner, AuthenticationFailureLimiter? limiter = null,
        IPasswordHasher<string>? passwordHasher = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _limiter = limiter ?? new(_clock);
        _passwordHasher = passwordHasher ?? Hasher;
        AddAccount(owner);
    }

    internal void AddAccount(UserEntity user)
    {
        var version = new CredentialVersion(user.UserId, user.UserName, user.PasswordHash,
            user.PasswordChangeRequired, user.AllowSyncBeforePasswordChange);
        lock (_gate)
        {
            if (!ValidName(user.UserName) || _byName.ContainsKey(user.UserName) || _byId.ContainsKey(user.UserId))
                throw new InvalidDataException("Invalid server account. Repair or restore server.db.");

            _byId.Add(version.UserId, version);
            _byName.Add(version.UserName, version);
        }
    }

    private CredentialVersion? GetVersion(string? userId, string? versionId)
    {
        lock (_gate)
            return userId is not null && _byId.TryGetValue(userId, out var version) && version.Id == versionId
                ? version : null;
    }

    // The desktop host watches only its local owner's credentials.
    private CredentialVersion Owner
    {
        get
        {
            lock (_gate)
                return _byId[HistoryService.HARD_CODED_USER_ID];
        }
    }

    public CancellationToken CredentialsChanged => Owner.Revoked.Token;
    public bool PasswordChangeRequired => Owner.PasswordChangeRequired;

    // Local checks (including password generation during a reset) are independent of network attempts.
    public bool Check(string name, string password)
    {
        var version = Owner;
        return name == version.UserName && VerifyPassword(version, password) && version == Owner;
    }

    private bool VerifyPassword(CredentialVersion version, string password)
    {
        if (string.IsNullOrEmpty(version.PasswordHash))
            return false;

        try
        {
            var result = _passwordHasher.VerifyHashedPassword(version.UserName, version.PasswordHash, password);
            return result != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            // Identity throws for malformed Base64 instead of returning Failed.
            return false;
        }
    }

    internal sealed record AuthenticatedAccount(
        string UserId, string UserName, string VersionId, bool PasswordChangeRequired, bool IsOwner);

    internal (AuthenticatedAccount? Account, TimeSpan RetryAfter) Authenticate(
        IPAddress? source, string name, string password, bool useBasicCache = false)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(password))
            return (null, TimeSpan.Zero);

        var retryAfter = _limiter.GetRetryAfter(source);
        if (retryAfter > TimeSpan.Zero)
            return (null, retryAfter);

        CredentialVersion? version;
        lock (_gate)
            version = _byName.GetValueOrDefault(name);

        var (verified, delay) = _limiter.Verify(source, version?.UserId,
            () => version is null ? null : VerifyCurrent(version, password, useBasicCache: useBasicCache));
        if (verified != true || version is null)
            return (null, delay);

        return (new(version.UserId, version.UserName, version.Id, version.PasswordChangeRequired, version.IsOwner), delay);
    }

    private bool? VerifyCurrent(CredentialVersion version, string password, string? sessionId = null,
        bool useBasicCache = false)
    {
        var cached = useBasicCache && version.BasicCache?.Matches(password) == true;
        var verified = cached || VerifyPassword(version, password);
        lock (_gate)
        {
            if (version != _byId[version.UserId] ||
                (sessionId is not null && !version.HasSession(sessionId, _clock.GetUtcNow())))
                return null;

            // Concurrent cold requests may verify independently. Only the first success starts the lifetime.
            if (useBasicCache && !cached && verified && version.BasicCache?.IsActive != true)
            {
                version.BasicCache?.Dispose();
                version.BasicCache = new BasicPasswordCache(password, _clock);
            }
            return verified;
        }
    }

    internal bool CanUseBasic(string? userId, string? versionId, bool allowsLegacySync)
    {
        var version = GetVersion(userId, versionId);
        return version is not null && (!version.PasswordChangeRequired ||
            (allowsLegacySync && version.IsOwner && version.AllowSyncBeforePasswordChange));
    }

    internal CancellationToken GetCredentialRevocation(string? userId, string? versionId) =>
        GetVersion(userId, versionId)?.Revoked.Token ?? new CancellationToken(canceled: true);

    internal string? StartWebSession(AuthenticatedAccount account, string? previousUserId, string? previousId,
        DateTimeOffset now, DateTimeOffset expiresUtc, int passwordBytes, CancellationToken token)
    {
        lock (_gate)
        {
            if (GetVersion(account.UserId, account.VersionId) is not { } version)
                return null;

            token.ThrowIfCancellationRequested();
            if (previousUserId is not null && previousId is not null)
                EndWebSession(previousUserId, previousId);

            // A later rename supplies only the new name. Keep the remaining Basic header budget in memory.
            version.MaxUserNameBytes = MaxCredentialBytes - passwordBytes;

            // Each credential version owns its logins, in creation order. Basic requests never take a slot.
            var sessions = version.WebSessions;
            sessions.RemoveAll(s => s.ExpiresUtc <= now);
            if (sessions.Count >= MaxWebSessions)
                sessions.RemoveAt(0);

            var session = new WebSession(Guid.NewGuid().ToString("N"), expiresUtc);
            sessions.Add(session);
            return session.Id;
        }
    }

    internal CancellationToken GetWebSessionRevocation(string? userId, string? versionId, string? sessionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            var version = GetVersion(userId, versionId);
            return version is not null && version.HasSession(sessionId, now)
                ? version.Revoked.Token : new CancellationToken(canceled: true);
        }
    }

    internal void EndWebSession(string userId, string sessionId)
    {
        lock (_gate)
            _byId.GetValueOrDefault(userId)?.WebSessions.RemoveAll(s => s.Id == sessionId);
    }

    internal (CredentialChangeResult Result, TimeSpan RetryAfter) SetInitialCredentials(ServerDbContext db,
        string userId, string? versionId, string? webSessionId, IPAddress? source,
        string userName, string newPassword, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var version = GetVersion(userId, versionId);
        if (version is null || webSessionId is null)
            return (CredentialChangeResult.Unauthorized, TimeSpan.Zero);
        if (!version.PasswordChangeRequired)
            return (CredentialChangeResult.Forbidden, TimeSpan.Zero);

        var retryAfter = _limiter.GetRetryAfter(source, userId);
        if (retryAfter > TimeSpan.Zero)
            return (CredentialChangeResult.Unauthorized, retryAfter);

        if (userName != version.UserName)
            ValidateNewName(version, userName, MaxCredentialBytes);
        if (string.IsNullOrWhiteSpace(newPassword) ||
            Encoding.UTF8.GetByteCount(userName) + Encoding.UTF8.GetByteCount(newPassword) > MaxCredentialBytes ||
            VerifyPassword(version, newPassword))
            throw new ArgumentException("Choose a different, non-blank password.", nameof(newPassword));

        token.ThrowIfCancellationRequested();
        var updated = new CredentialVersion(userId, userName, Hasher.HashPassword(userName, newPassword),
            passwordChangeRequired: false);
        var result = CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.UserName, userName)
            .SetProperty(user => user.PasswordHash, updated.PasswordHash)
            .SetProperty(user => user.PasswordChangeRequired, false)
            .SetProperty(user => user.AllowSyncBeforePasswordChange, false)), token);
        return (result, TimeSpan.Zero);
    }

    internal (CredentialChangeResult Result, TimeSpan RetryAfter) ChangePassword(ServerDbContext db,
        string userId, string? versionId, string? webSessionId, IPAddress? source,
        string currentPassword, string newPassword, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var version = GetVersion(userId, versionId);
        if (version is null || webSessionId is null)
            return (CredentialChangeResult.Unauthorized, TimeSpan.Zero);
        if (string.IsNullOrEmpty(currentPassword))
            return (CredentialChangeResult.IncorrectCurrentPassword, TimeSpan.Zero);

        // The session already identifies the account. Check both limits before hashing the current password.
        var (verified, retryAfter) = _limiter.Verify(source, userId,
            () => VerifyCurrent(version, currentPassword, webSessionId));
        if (verified is null)
            return (CredentialChangeResult.Unauthorized, retryAfter);
        if (!verified.Value)
            return (CredentialChangeResult.IncorrectCurrentPassword, TimeSpan.Zero);

        var name = version.UserName;
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword == currentPassword ||
            Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(newPassword) > MaxCredentialBytes)
            throw new ArgumentException("Choose a different, non-blank password that fits in the Basic header.");

        token.ThrowIfCancellationRequested();
        var updated = new CredentialVersion(userId, name, Hasher.HashPassword(name, newPassword), passwordChangeRequired: false);
        var result = CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.PasswordHash, updated.PasswordHash)
            .SetProperty(user => user.PasswordChangeRequired, false)
            .SetProperty(user => user.AllowSyncBeforePasswordChange, false)), token);
        return (result, TimeSpan.Zero);
    }

    internal CredentialChangeResult ChangeUserName(ServerDbContext db, string userId, string? versionId,
        string? webSessionId, string userName, CancellationToken token)
    {
        var version = GetVersion(userId, versionId);
        if (version is null || version.PasswordChangeRequired)
            return CredentialChangeResult.Unauthorized;

        ValidateNewName(version, userName, version.MaxUserNameBytes);
        var updated = new CredentialVersion(userId, userName, version.PasswordHash, passwordChangeRequired: false);
        return CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.UserName, userName)), token);
    }

    private static void ValidateNewName(CredentialVersion version, string userName, int maxBytes)
    {
        if (!ValidName(userName) || userName == version.UserName || userName.Any(char.IsControl) ||
            IsUserNameTooLong(userName) || Encoding.UTF8.GetByteCount(userName) > maxBytes)
            throw new ArgumentException("Choose a different, valid username that fits in the Basic header.", nameof(userName));
    }

    public (string UserName, string Password) ResetOwner(ServerDbContext db, CancellationToken expectedVersion)
    {
        CredentialVersion version;
        (string UserName, string Password, string Hash) reset;
        lock (_gate)
        {
            version = Owner;
            if (version.Revoked.Token != expectedVersion)
                throw new InvalidOperationException("The server owner credentials have changed.");

            reset = ServerAccountInitializer.ResetOwner(db, (version.UserName, version.PasswordHash));
            ReplaceVersion(version, new(version.UserId, reset.UserName, reset.Hash, passwordChangeRequired: true));
        }
        Revoke(version);
        return (reset.UserName, reset.Password);
    }

    private CredentialChangeResult CommitChange(ServerDbContext db, CredentialVersion version, string? webSessionId,
        CredentialVersion updated, Func<IQueryable<UserEntity>, int> save, CancellationToken token)
    {
        lock (_gate)
        {
            if (_byId[version.UserId] != version || !version.HasSession(webSessionId, _clock.GetUtcNow()))
                return CredentialChangeResult.Unauthorized;

            // Commit only the requested fields before switching credentials and revoking old connections.
            var target = db.Users.Where(user => user.UserId == version.UserId &&
                user.UserName == version.UserName && user.PasswordHash == version.PasswordHash);
            token.ThrowIfCancellationRequested();
            try
            {
                if (save(target) != 1)
                    return CredentialChangeResult.Unauthorized;
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == SQLitePCL.raw.SQLITE_CONSTRAINT_UNIQUE)
            {
                throw new ArgumentException("The username is already in use.", nameof(updated), ex);
            }

            ReplaceVersion(version, updated);
        }
        Revoke(version);
        return CredentialChangeResult.Success;
    }

    // Called under the same lock as the database write. Release it before disconnecting clients.
    private void ReplaceVersion(CredentialVersion previous, CredentialVersion updated)
    {
        if (updated.PasswordHash != previous.PasswordHash)
            _limiter.ClearAfterPasswordChange(previous.UserId);
        _byName.Remove(previous.UserName);
        _byName.Add(updated.UserName, updated);
        _byId[updated.UserId] = updated;
    }

    private static void Revoke(CredentialVersion version)
    {
        version.BasicCache?.Dispose();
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
}
