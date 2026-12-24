namespace SyncClipboard.Server.Core.Models;

public enum UserRole
{
    User,
    Owner
}

public sealed class UserEntity
{
    public required string UserId { get; init; }
    public required string UserName { get; set; }
    public required string PasswordHash { get; set; }
    public UserRole Role { get; init; } = UserRole.User;
    public string? Group { get; init; }
    // Last measured total in bytes. Null until the first successful measurement.
    public long? HistoryBytes { get; set; }
    public bool AllowSyncBeforePasswordChange { get; set; }
    public required bool PasswordChangeRequired { get; set; }
}
