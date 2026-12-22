namespace SyncClipboard.Server.Core.Models;

public sealed class UserEntity
{
    public required string UserId { get; init; }
    public required string UserName { get; set; }
    public required string PasswordHash { get; set; }
    public bool AllowSyncBeforePasswordChange { get; set; }
    public required bool PasswordChangeRequired { get; set; }
}
