namespace SyncClipboard.Server.Core.Models;

public sealed class UserHistorySettingsEntity
{
    public required string UserId { get; init; }
    public uint MaxSavedHistoryCount { get; set; } = 1000;
    public uint HistoryRetentionMinutes { get; set; }
    public bool ProtectTaggedRecords { get; set; } = true;
    public bool ProtectTitledRecords { get; set; } = true;
}
