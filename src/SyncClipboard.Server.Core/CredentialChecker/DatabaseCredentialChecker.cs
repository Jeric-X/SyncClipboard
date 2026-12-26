using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Server.Core.Utilities;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Claims;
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

    // Retention or a quota request may be the first operation after startup,
    // before login credentials for this account are loaded.
    private sealed class Account
    {
        public CredentialVersion? Version { get; set; }
        public UserOperations Operations { get; } = new();
    }

    private sealed class CredentialVersion(string userId, string userName, string passwordHash,
        UserRole role, bool passwordChangeRequired, bool allowSyncBeforePasswordChange = false,
        UserState state = UserState.Enabled, CancellationTokenSource? disabled = null)
    {
        public Lock Gate { get; } = new();
        public string UserId { get; } = userId;
        public UserRole Role { get; } = role;
        public UserState State { get; } = state;
        public bool IsOwner => Role == UserRole.Owner;
        public UserSummary Summary => new(UserId, UserName, IsOwner, State, PasswordChangeRequired, Id);
        public string UserName { get; } = userName;
        public string PasswordHash { get; } = passwordHash;
        public bool PasswordChangeRequired { get; } = passwordChangeRequired;
        public bool AllowSyncBeforePasswordChange { get; } = allowSyncBeforePasswordChange;

        public CredentialVersion WithCredentials(string name, string hash, bool requiresChange = false) =>
            new(UserId, name, hash, Role, requiresChange, disabled: Disabled);

        public CredentialVersion WithState(UserState next) =>
            new(UserId, UserName, PasswordHash, Role, PasswordChangeRequired, AllowSyncBeforePasswordChange, next);

        public int MaxUserNameBytes { get; set; }
        public List<WebSession> WebSessions { get; } = [];
        public bool HasSession(string? sessionId, DateTimeOffset now) =>
            WebSessions.Exists(s => s.Id == sessionId && s.ExpiresUtc > now);

        public volatile BasicPasswordCache? BasicCache;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Revoked { get; } = new();
        // A credential edit must survive its own commit, but never an account disable.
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
    private readonly Dictionary<string, Account> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CredentialVersion> _byName = new(StringComparer.Ordinal);

    internal DatabaseCredentialChecker(UserEntity owner, AuthenticationFailureLimiter? limiter = null,
        IPasswordHasher<string>? passwordHasher = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _limiter = limiter ?? new(_clock);
        _passwordHasher = passwordHasher ?? Hasher;
        AddAccount(owner);
    }

    internal UserSummary AddAccount(UserEntity user, bool created = false)
    {
        if (created)
            _limiter.ClearAfterPasswordChange(user.UserId);

        var version = new CredentialVersion(user.UserId, user.UserName, user.PasswordHash,
            user.Role, user.PasswordChangeRequired, user.AllowSyncBeforePasswordChange, user.State);
        lock (_indexGate)
        {
            var account = _byId.GetValueOrDefault(user.UserId);
            if (!ValidName(user.UserName) || (!created && _byName.ContainsKey(user.UserName))
                || account?.Version is { State: not UserState.Deleting })
                throw new InvalidDataException("Invalid server account. Repair or restore server.db.");

            // A new row may reuse the ID before the old deletion worker returns.
            if (account is null || account.Version is not null)
                _byId[user.UserId] = account = new Account();
            account.Version = version;
            // A concurrent rename can release this name in SQLite before publishing its new version.
            if (version.State == UserState.Enabled)
                _byName[version.UserName] = version;
            return version.Summary;
        }
    }

    private CredentialVersion? FindAccount(string userId)
    {
        lock (_indexGate)
            return _byId.GetValueOrDefault(userId)?.Version;
    }

    // Disabled accounts still have a management version, but cannot authenticate.
    internal string? GetAccountVersion(string userId) => FindAccount(userId)?.Id;

    internal UserSummary? GetSummary(UserEntity user)
    {
        if (FindAccount(user.UserId) is { } version)
            return version.Summary;
        // Cleanup can finish between reading the row and publishing the list.
        if (user.State is UserState.Deleting or UserState.DeletionFailed)
            return null;

        return AddAccount(user);
    }

    private CredentialVersion? GetVersion(string? userId, string? versionId)
    {
        var version = userId is null ? null : FindAccount(userId);
        return version?.State == UserState.Enabled && version.Id == versionId ? version : null;
    }

    // The account may have changed while we were verifying a password or waiting for its lock.
    private bool IsCurrent(CredentialVersion version) => FindAccount(version.UserId) == version;

    // The desktop host watches only its local owner's credentials.
    private CredentialVersion Owner
    {
        get
        {
            lock (_indexGate)
                return _byId.Values.Single(account => account.Version?.IsOwner == true).Version!;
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

    internal CancellationToken GetWebSessionRevocation(string? userId, string? versionId, string? sessionId,
        DateTimeOffset now, bool changesCredentials = false)
    {
        if (GetVersion(userId, versionId) is not { } version)
            return new CancellationToken(canceled: true);

        lock (version.Gate)
        {
            if (!IsCurrent(version) || !version.HasSession(sessionId, now))
                return new CancellationToken(canceled: true);

            return changesCredentials ? version.Disabled.Token : version.Revoked.Token;
        }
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
        var updated = version.WithCredentials(name, Hasher.HashPassword(name, newPassword));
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
        var updated = version.WithCredentials(userName, version.PasswordHash);
        return CommitChange(db, version, webSessionId, updated, users => users.ExecuteUpdate(setters => setters
            .SetProperty(user => user.UserName, userName)), token);
    }

    private static void ValidateNewName(CredentialVersion version, string userName, int maxBytes)
    {
        if (!IsValidNewName(userName) || userName == version.UserName || Encoding.UTF8.GetByteCount(userName) > maxBytes)
            throw new ArgumentException("Choose a different, valid username that fits in the Basic header.", nameof(userName));
    }

    internal static bool IsValidNewName([NotNullWhen(true)] string? name) =>
        GetNewNameError(name) is null;

    internal static string? GetNewNameError(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return "must not be empty.";
        if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]))
            return "does not support leading or trailing whitespace.";
        if (IsUserNameTooLong(name))
            return $"must not exceed {MaxUserNameRunes} characters.";

        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value == ':' || IsInvisible(rune))
            {
                var character = rune.Value == ':' ? "':' (U+003A)" : $"U+{rune.Value:X4}";
                return $"does not support {character}.";
            }
        }
        return null;
    }

    // Include Braille Pattern Blank and Default_Ignorable_Code_Point ranges not covered by Format
    // (Unicode DerivedCoreProperties.txt).
    private static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format ||
        rune.Value == 0x2800 ||
        rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or
            0x2065 or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xFFF0 and <= 0xFFF8) or
            (>= 0xE0000 and <= 0xE0FFF);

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

    private CredentialVersion GetManager(ClaimsPrincipal actor)
    {
        var id = actor.FindFirstValue(ClaimTypes.NameIdentifier);
        var version = actor.FindFirstValue(WebAuthentication.CredentialVersionClaim);
        return GetVersion(id, version) ?? throw new UserManagementException(401, "unauthorized");
    }

    private void CheckManager(CredentialVersion owner, ClaimsPrincipal actor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrent(owner) || !owner.HasSession(actor.FindFirstValue(ClaimTypes.Sid), _clock.GetUtcNow()))
            throw new UserManagementException(401, "unauthorized");
        if (!owner.IsOwner || owner.PasswordChangeRequired)
            throw new UserManagementException(403, "forbidden");
    }

    internal T WithManager<T>(ClaimsPrincipal actor, Func<Action, T> action, CancellationToken token)
    {
        var owner = GetManager(actor);
        lock (owner.Gate)
        {
            void Check() => CheckManager(owner, actor, token);
            Check();
            return action(Check);
        }
    }

    // Keep the authorizing session and the target stable through commit and publication.
    private UserSummary ChangeTarget(ClaimsPrincipal actor, string targetId, string expectedVersion,
        Func<CredentialVersion, Action, CredentialVersion> change, CancellationToken token)
    {
        var owner = GetManager(actor);
        var target = FindAccount(targetId);
        var updated = WithAccountLocks(owner, target, () =>
        {
            void Check() => CheckManager(owner, actor, token);
            Check();
            if (target is null)
                throw new UserManagementException(404, "user_not_found");
            if (target.Role != UserRole.User)
                throw new UserManagementException(403, "owner_protected");
            if (!IsCurrent(target) || target.Id != expectedVersion)
                throw new UserManagementException(412, "stale_revision");

            var next = change(target, Check);
            if (next != target)
                ReplaceVersion(target, next);
            return next;
        }, token);

        if (target?.State == UserState.Enabled)
        {
            Revoke(target);
            Cancel(target.Disabled);
        }
        return updated.Summary;
    }

    internal string ChangeAccountState(ClaimsPrincipal actor, string id, string revision, UserState state,
        Action<UserState, Action> save, CancellationToken token) =>
        ChangeTarget(actor, id, revision, (target, check) =>
        {
            if (target.State == UserState.Deleting && state == UserState.Deleting)
                return target;
            if ((target.State, state) is not ((UserState.Enabled, UserState.Disabled)
                or (UserState.Disabled, UserState.Enabled or UserState.Deleting)
                or (UserState.DeletionFailed, UserState.Deleting)))
                throw new UserManagementException(409, "invalid_user_state");

            var next = target.WithState(state);
            save(target.State, check);
            return next;
        }, token).Revision;

    internal UserSummary ResetPassword(ClaimsPrincipal actor, string id, string revision, string password,
        Action<string, Action> save, CancellationToken token) =>
        ChangeTarget(actor, id, revision, (target, check) =>
        {
            if (target.State != UserState.Enabled)
                throw new UserManagementException(409, "invalid_user_state");

            var hash = HashInitialPassword(target.UserName, password);
            var next = new CredentialVersion(id, target.UserName, hash, UserRole.User, passwordChangeRequired: true);
            save(hash, check);
            return next;
        }, token);

    internal UserOperations? GetOperations(string userId, string versionId)
    {
        lock (_indexGate)
        {
            var account = _byId.GetValueOrDefault(userId);
            return account?.Version?.Id == versionId ? account.Operations : null;
        }
    }

    internal async Task<UserOperations?> GetTargetAsync(ServerDbContext db, string userId, CancellationToken token)
    {
        lock (_indexGate)
        {
            if (_byId.TryGetValue(userId, out var account))
                return account.Operations;
        }

        // Only a real account may occupy a slot. This does not enable login.
        if (!await db.Users.AnyAsync(u => u.UserId == userId && (u.State == UserState.Enabled || u.State == UserState.Disabled), token))
            return null;

        lock (_indexGate)
        {
            if (!_byId.TryGetValue(userId, out var account))
                _byId.Add(userId, account = new Account());
            return account.Operations;
        }
    }

    internal UserOperations? GetDeletion(string userId, string revision)
    {
        lock (_indexGate)
        {
            var account = _byId.GetValueOrDefault(userId);
            return account?.Version is { State: UserState.Deleting } version && version.Id == revision
                ? account.Operations : null;
        }
    }

    internal void FinishDeletion(string userId, string revision, bool failed)
    {
        lock (_indexGate)
        {
            if (!_byId.TryGetValue(userId, out var account) || account.Version?.Id != revision)
                return;

            if (failed)
                account.Version = account.Version.WithState(UserState.DeletionFailed);
            else
                _byId.Remove(userId);
        }
    }

    // Called with the old version locked. Publish both indexes before releasing that version.
    private void ReplaceVersion(CredentialVersion previous, CredentialVersion updated)
    {
        if (updated.PasswordHash != previous.PasswordHash)
            _limiter.ClearAfterPasswordChange(previous.UserId);
        lock (_indexGate)
        {
            // Another account may already have claimed the old name after this database write committed.
            if (_byName.GetValueOrDefault(previous.UserName) == previous)
                _byName.Remove(previous.UserName);
            if (updated.State == UserState.Enabled)
                _byName[updated.UserName] = updated;
            _byId[updated.UserId].Version = updated;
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
