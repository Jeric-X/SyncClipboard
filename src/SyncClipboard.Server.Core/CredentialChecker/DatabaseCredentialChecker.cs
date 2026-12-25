using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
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

    private static readonly PasswordHasher<string> Hasher = new(Options.Create(new PasswordHasherOptions
    {
        IterationCount = 100_000
    }));
    private readonly AuthenticationFailureLimiter _limiter;
    private readonly IPasswordHasher<string> _passwordHasher;
    private readonly TimeProvider _clock;
    internal UserLifetimeRegistry Lifetimes { get; } = new();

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

        if (!ValidName(user.UserName))
            throw new InvalidDataException("Invalid server account. Repair or restore server.db.");

        Lifetimes.Add(FromUser(user));
    }

    private UserCredentials? GetVersion(string? userId, string? versionId)
    {
        var version = userId is null ? null : Lifetimes.FindById(userId);
        return version?.Id == versionId ? version : null;
    }

    // The account may have changed while we were verifying a password or waiting for its lock.
    private bool IsCurrent(UserCredentials version) => Lifetimes.FindById(version.UserId) == version;

    // The desktop host watches only its local owner's credentials.
    private UserCredentials Owner => Lifetimes.Owner.Credentials;
    public CancellationToken CredentialsChanged => Lifetimes.Owner.Changed;
    public bool PasswordChangeRequired => Owner.PasswordChangeRequired;

    // Local checks (including password generation during a reset) are independent of network attempts.
    public bool Check(string name, string password)
    {
        var version = Owner;
        return name == version.UserName && VerifyPassword(version, password) && version == Owner;
    }

    private bool VerifyPassword(UserCredentials version, string password)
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

        var version = Lifetimes.FindByName(name);

        var (verified, delay) = _limiter.Verify(source, version?.UserId,
            () => version is null ? null : VerifyCurrent(version, password, useBasicCache: useBasicCache));
        if (verified != true || version is null)
            return (null, delay);

        return (new(version.UserId, version.UserName, version.Id, version.PasswordChangeRequired, version.IsOwner), delay);
    }

    private bool? VerifyCurrent(UserCredentials version, string password, string? sessionId = null,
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
        Lifetimes.CredentialsChanged(userId, versionId);

    internal string? StartWebSession(AuthenticatedAccount account, string? previousUserId, string? previousId,
        DateTimeOffset now, DateTimeOffset expiresUtc, int passwordBytes, CancellationToken token)
    {
        if (GetVersion(account.UserId, account.VersionId) is not { } version)
            return null;

        var previous = previousUserId is null ? null : Lifetimes.FindById(previousUserId);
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

    private static T WithAccountLocks<T>(UserCredentials version, UserCredentials? previous,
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
                ? GetCredentialRevocation(userId, versionId) : new CancellationToken(canceled: true);
    }

    internal void EndWebSession(string userId, string sessionId)
    {
        if (Lifetimes.FindById(userId) is { } version)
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

    private static void ValidateNewName(UserCredentials version, string userName, int maxBytes)
    {
        if (!ValidName(userName) || userName == version.UserName || userName.Any(char.IsControl) ||
            IsUserNameTooLong(userName) || Encoding.UTF8.GetByteCount(userName) > maxBytes)
            throw new ArgumentException("Choose a different, valid username that fits in the Basic header.", nameof(userName));
    }

    public (string UserName, string Password) ResetOwner(ServerDbContext db, CancellationToken expectedVersion)
    {
        var version = Owner;
        (string UserName, string Password, string Hash) reset;
        Action? revoke;
        lock (version.Gate)
        {
            if (!IsCurrent(version) || CredentialsChanged != expectedVersion)
                throw new InvalidOperationException("The server owner credentials have changed.");

            reset = ServerAccountInitializer.ResetOwner(db, (version.UserId, version.UserName, version.PasswordHash));
            revoke = ReplaceVersion(version, version.WithCredentials(reset.UserName, reset.Hash, requiresChange: true));
        }
        revoke?.Invoke();
        return (reset.UserName, reset.Password);
    }

    private CredentialChangeResult CommitChange(ServerDbContext db, UserCredentials version, string? webSessionId,
        UserCredentials updated, Func<IQueryable<UserEntity>, int> save, CancellationToken token)
    {
        Action? revoke;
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

            revoke = ReplaceVersion(version, updated);
        }
        revoke?.Invoke();
        return CredentialChangeResult.Success;
    }

    private static UserCredentials FromUser(UserEntity user) =>
        new(user.UserId, user.UserName, user.PasswordHash, user.Role, user.PasswordChangeRequired,
            user.AllowSyncBeforePasswordChange);

    // Keep both the authorizing session and the target stable through commit and publication.
    internal UserEntity? CommitManagementChange(string ownerId, string? versionId, string? sessionId, string targetId,
        Func<Func<bool>, UserEntity> save, CancellationToken token)
    {
        if (GetVersion(ownerId, versionId) is not { IsOwner: true, PasswordChangeRequired: false } owner)
            return null;

        bool HasSession() => IsCurrent(owner) && owner.HasSession(sessionId, _clock.GetUtcNow());

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var target = Lifetimes.FindById(targetId);
            UserEntity? updated = null;
            Action? revoke = null;
            var retry = WithAccountLocks(owner, target, () =>
            {
                if (!HasSession())
                    return false;
                if (Lifetimes.FindById(targetId) != target)
                    return true;

                updated = save(HasSession);
                revoke = ReplaceVersion(target, updated.State == UserState.Enabled ? FromUser(updated) : null);
                return false;
            }, token);

            if (retry)
                continue;
            revoke?.Invoke();
            return updated;
        }
    }

    private Action? ReplaceVersion(UserCredentials? previous, UserCredentials? updated)
    {
        if (previous is not null && updated is not null && updated.PasswordHash != previous.PasswordHash)
            _limiter.ClearAfterPasswordChange(previous.UserId);
        return Lifetimes.Replace(previous, updated);
    }

    internal void ForgetLoginFailures(string userId) => _limiter.ClearAfterPasswordChange(userId);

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
