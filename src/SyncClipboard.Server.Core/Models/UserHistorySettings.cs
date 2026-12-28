using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed class UserHistorySettings
{
    public required uint MaxSavedHistoryCount { get; init; }
    public required uint HistoryRetentionMinutes { get; init; }
    public required bool ProtectTaggedRecords { get; init; }
    public required bool ProtectTitledRecords { get; init; }
}
