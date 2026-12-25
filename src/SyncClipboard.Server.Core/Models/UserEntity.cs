namespace SyncClipboard.Server.Core.Models;

public enum UserRole
{
    User,
    Owner
}

public enum UserState
{
    Enabled,
    Disabled,
    Deleting
}

public sealed class UserEntity
{
    public required string UserId { get; init; }
    public required string UserName { get; set; }
    public required string PasswordHash { get; set; }
    public UserRole Role { get; init; } = UserRole.User;
    public UserState State { get; set; }
    public bool DeletionFailed { get; set; }
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
    public string? Group { get; init; }
    public bool AllowSyncBeforePasswordChange { get; set; }
    public required bool PasswordChangeRequired { get; set; }
}
