using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Models;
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
        UserRole role, bool passwordChangeRequired, bool allowSyncBeforePasswordChange = false,
        CancellationTokenSource? disabled = null)
    {
        public Lock Gate { get; } = new();
        public string UserId { get; } = userId;
        public UserRole Role { get; } = role;
        public bool IsOwner => Role == UserRole.Owner;
        public string UserName { get; } = userName;
        public string PasswordHash { get; } = passwordHash;
        public bool PasswordChangeRequired { get; } = passwordChangeRequired;
        public bool AllowSyncBeforePasswordChange { get; } = allowSyncBeforePasswordChange;

        public CredentialVersion WithCredentials(string name, string hash, bool requiresChange = false) =>
            new(UserId, name, hash, Role, requiresChange, disabled: Disabled);

        public int MaxUserNameBytes { get; set; }
        public List<WebSession> WebSessions { get; } = [];
        public bool HasSession(string? sessionId, DateTimeOffset now) =>
            WebSessions.Exists(s => s.Id == sessionId && s.ExpiresUtc > now);

        public volatile BasicPasswordCache? BasicCache;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Revoked { get; } = new();
        // Credential edits keep the account enabled. Re-enabling starts a new lifetime.
        public CancellationTokenSource Disabled { get; } = disabled ?? new();
    }

    private static readonly PasswordHasher<string> Hasher = new(Options.Create(new PasswordHasherOptions
    {
        IterationCount = 100_000
    }));
    private readonly AuthenticationFailureLimiter _limiter;
    private readonly IPasswordHasher<string> _passwordHasher;
    private readonly TimeProvider _clock;
    // Never wait for an account or perform database work while holding the index lock.
    private readonly Lock _indexGate = new();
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
        if (user.State != UserState.Enabled)
            return;

        var version = FromUser(user);
        lock (_indexGate)
        {
            if (!ValidName(user.UserName) || _byName.ContainsKey(user.UserName) || _byId.ContainsKey(user.UserId))
                throw new InvalidDataException("Invalid server account. Repair or restore server.db.");

            _byId.Add(version.UserId, version);
            _byName.Add(version.UserName, version);
        }
    }

    private CredentialVersion? FindAccount(string userId)
    {
        lock (_indexGate)
            return _byId.GetValueOrDefault(userId);
    }

    private CredentialVersion? GetVersion(string? userId, string? versionId)
    {
        var version = userId is null ? null : FindAccount(userId);
        return version?.Id == versionId ? version : null;
    }

    // The account may have changed while we were verifying a password or waiting for its lock.
    private bool IsCurrent(CredentialVersion version) => FindAccount(version.UserId) == version;

    // The desktop host watches only its local owner's credentials.
    private CredentialVersion Owner
    {
        get
        {
            lock (_indexGate)
                return _byId.Values.Single(version => version.IsOwner);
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
        lock (_indexGate)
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
        lock (version.Gate)
        {
            if (!IsCurrent(version) || (sessionId is not null && !version.HasSession(sessionId, _clock.GetUtcNow())))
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

    internal CancellationToken GetAccountDisabled(string userId, string? versionId) =>
        GetVersion(userId, versionId)?.Disabled.Token ?? new CancellationToken(canceled: true);

    internal string? StartWebSession(AuthenticatedAccount account, string? previousUserId, string? previousId,
        DateTimeOffset now, DateTimeOffset expiresUtc, int passwordBytes, CancellationToken token)
    {
        if (GetVersion(account.UserId, account.VersionId) is not { } version)
            return null;

        var previous = previousUserId is null ? null : FindAccount(previousUserId);
        return WithAccountLocks(version, previous, StartSession, token);

        string? StartSession()
        {
            if (!IsCurrent(version))
                return null;

            token.ThrowIfCancellationRequested();
            previous?.WebSessions.RemoveAll(s => s.Id == previousId);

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

    private static T WithAccountLocks<T>(CredentialVersion version, CredentialVersion? previous,
        Func<T> action, CancellationToken token)
    {
        if (previous is null || previous == version)
        {
            lock (version.Gate)
                return action();
        }

        // Account switches and management writes must acquire the two locks in the same order.
        var (first, second) = string.CompareOrdinal(previous.UserId, version.UserId) < 0
            ? (previous, version) : (version, previous);
        while (true)
        {
            lock (first.Gate)
            {
                if (second.Gate.TryEnter())
                {
                    try
                    {
                        return action();
                    }
                    finally
                    {
                        second.Gate.Exit();
                    }
                }
            }

            // Wait without holding the other account's lock, then retry in the original order.
            lock (second.Gate)
                token.ThrowIfCancellationRequested();
        }
    }

    internal CancellationToken GetWebSessionRevocation(string? userId, string? versionId, string? sessionId, DateTimeOffset now)
    {
        if (GetVersion(userId, versionId) is not { } version)
            return new CancellationToken(canceled: true);

        lock (version.Gate)
            return IsCurrent(version) && version.HasSession(sessionId, now)
                ? version.Revoked.Token : new CancellationToken(canceled: true);
    }

    internal void EndWebSession(string userId, string sessionId)
    {
        if (FindAccount(userId) is { } version)
        {
            lock (version.Gate)
                version.WebSessions.RemoveAll(s => s.Id == sessionId);
        }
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
        var updated = version.WithCredentials(userName, Hasher.HashPassword(userName, newPassword));
        var revision = Guid.NewGuid().ToString("N");
        var result = CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.Revision, revision)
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
        var updated = version.WithCredentials(name, Hasher.HashPassword(name, newPassword));
        var revision = Guid.NewGuid().ToString("N");
        var result = CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.Revision, revision)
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
        var updated = version.WithCredentials(userName, version.PasswordHash);
        var revision = Guid.NewGuid().ToString("N");
        return CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.Revision, revision)
            .SetProperty(user => user.UserName, userName)), token);
    }

    private static void ValidateNewName(CredentialVersion version, string userName, int maxBytes)
    {
        if (!ValidNewName(userName) || userName == version.UserName || Encoding.UTF8.GetByteCount(userName) > maxBytes)
            throw new ArgumentException("Choose a different, valid username that fits in the Basic header.", nameof(userName));
    }

    internal static bool ValidNewName([NotNullWhen(true)] string? name) =>
        ValidName(name) && !name.Any(char.IsControl) && !IsUserNameTooLong(name);

    public (string UserName, string Password) ResetOwner(ServerDbContext db, CancellationToken expectedVersion)
    {
        var version = Owner;
        (string UserName, string Password, string Hash) reset;
        lock (version.Gate)
        {
            if (!IsCurrent(version) || version.Revoked.Token != expectedVersion)
                throw new InvalidOperationException("The server owner credentials have changed.");

            reset = ServerAccountInitializer.ResetOwner(db, (version.UserId, version.UserName, version.PasswordHash));
            ReplaceVersion(version, version.WithCredentials(reset.UserName, reset.Hash, requiresChange: true));
        }
        Revoke(version);
        return (reset.UserName, reset.Password);
    }

    private CredentialChangeResult CommitChange(ServerDbContext db, CredentialVersion version, string? webSessionId,
        CredentialVersion updated, Func<IQueryable<UserEntity>, int> save, CancellationToken token)
    {
        lock (version.Gate)
        {
            if (!IsCurrent(version) || !version.HasSession(webSessionId, _clock.GetUtcNow()))
                return CredentialChangeResult.Unauthorized;

            // Commit only the requested fields before switching credentials and revoking old connections.
            var target = db.Users.Where(user => user.UserId == version.UserId && user.Role == version.Role &&
                user.State == UserState.Enabled &&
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

    private static CredentialVersion FromUser(UserEntity user, CancellationTokenSource? disabled = null) =>
        new(user.UserId, user.UserName, user.PasswordHash, user.Role, user.PasswordChangeRequired,
            user.AllowSyncBeforePasswordChange, disabled);

    // Keep both the authorizing session and the target stable through commit and publication.
    internal UserEntity? CommitManagementChange(string ownerId, string? versionId, string? sessionId, string? targetId,
        Func<Func<bool>, UserEntity> save, CancellationToken token)
    {
        if (GetVersion(ownerId, versionId) is not { IsOwner: true, PasswordChangeRequired: false } owner)
            return null;

        bool HasSession() => IsCurrent(owner) && owner.HasSession(sessionId, _clock.GetUtcNow());

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var target = targetId is null ? null : FindAccount(targetId);
            UserEntity? updated = null;
            var retry = WithAccountLocks(owner, target, () =>
            {
                if (!HasSession())
                    return false;
                if (targetId is not null && FindAccount(targetId) != target)
                    return true;

                updated = save(HasSession);
                // A new account can reuse a deleted account's ID, but never its failed login attempts.
                if (targetId is null)
                    _limiter.ClearAfterPasswordChange(updated.UserId);
                ReplaceVersion(target, updated.State == UserState.Enabled ? FromUser(updated, target?.Disabled) : null);
                return false;
            }, token);

            if (retry)
                continue;
            if (updated is not null && target is not null)
            {
                Revoke(target);
                if (updated.State == UserState.Disabled)
                    Cancel(target.Disabled);
            }
            return updated;
        }
    }

    // Publish both indexes before releasing the account locks. Disabled accounts have no active version.
    private void ReplaceVersion(CredentialVersion? previous, CredentialVersion? updated)
    {
        if (previous is not null && updated is not null && updated.PasswordHash != previous.PasswordHash)
            _limiter.ClearAfterPasswordChange(previous.UserId);
        lock (_indexGate)
        {
            if (previous is not null)
            {
                // Another account may already have claimed the old name after this database write committed.
                if (_byName.GetValueOrDefault(previous.UserName) == previous)
                    _byName.Remove(previous.UserName);
                _byId.Remove(previous.UserId);
            }
            if (updated is not null)
            {
                _byName[updated.UserName] = updated;
                _byId[updated.UserId] = updated;
            }
        }
    }

    private static void Revoke(CredentialVersion version)
    {
        version.BasicCache?.Dispose();
        Cancel(version.Revoked);
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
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
