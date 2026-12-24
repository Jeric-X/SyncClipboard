using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Models;

public sealed class UserEntity
{
    // EF reads existing keys through the backing field, preserving legacy IDs for diagnosis.
    public required string UserId
    {
        get;
        init => field = ServerUserId.Normalize(value);
    }

    public required string UserName { get; set; }
    public required string PasswordHash { get; set; }
    public bool AllowSyncBeforePasswordChange { get; set; }
    public required bool PasswordChangeRequired { get; set; }
}
