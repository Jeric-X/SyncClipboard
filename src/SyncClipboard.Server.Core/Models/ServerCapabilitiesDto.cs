using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Models;

public class ServerCapabilitiesDto
{
    [JsonPropertyName("encryption")]
    public EncryptionMode? Encryption { get; init; }

    [JsonPropertyName("historySync")]
    public bool HistorySync { get; init; }

    [JsonPropertyName("historyTags")]
    public bool HistoryTags { get; init; }

    [JsonPropertyName("historyTitle")]
    public bool HistoryTitle { get; init; }
}
