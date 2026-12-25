using SyncClipboard.Server.Core.Models;

namespace SyncClipboard.Server.Core.CredentialChecker;

internal sealed record WebSession(string Id, DateTimeOffset ExpiresUtc);

internal sealed class UserCredentials(string userId, string userName, string passwordHash,
    UserRole role, bool passwordChangeRequired, bool allowSyncBeforePasswordChange = false)
{
    public Lock Gate { get; } = new();
    public string UserId { get; } = userId;
    public UserRole Role { get; } = role;
    public bool IsOwner => Role == UserRole.Owner;
    public string UserName { get; } = userName;
    public string PasswordHash { get; } = passwordHash;
    public bool PasswordChangeRequired { get; } = passwordChangeRequired;
    public bool AllowSyncBeforePasswordChange { get; } = allowSyncBeforePasswordChange;

    public UserCredentials WithCredentials(string name, string hash, bool requiresChange = false) =>
        new(UserId, name, hash, Role, requiresChange);

    public int MaxUserNameBytes { get; set; }
    public List<WebSession> WebSessions { get; } = [];
    public bool HasSession(string? sessionId, DateTimeOffset now) =>
        WebSessions.Exists(s => s.Id == sessionId && s.ExpiresUtc > now);

    public volatile BasicPasswordCache? BasicCache;
    public string Id { get; } = Guid.NewGuid().ToString("N");
}
