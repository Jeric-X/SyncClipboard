using SyncClipboard.Shared.Attributes;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncClipboard.Core.Models.UserConfigs;

[ConfigKey(ConfigKey, ConfigStorage.SyncClipboard)]
public record class ServerConfig
{
    public const string ConfigKey = "ServerService";

    public bool SwitchOn { get; set; } = false;
    public ushort Port { get; set; } = 5033;
    public bool EnableHttps { get; set; } = false;
    public string CertificatePemPath { get; set; } = string.Empty;
    public string CertificatePemKeyPath { get; set; } = string.Empty;
    public bool EnableCustomConfigurationFile { get; set; } = false;
    public string CustomConfigurationFilePath { get; set; } = string.Empty;

    // Round-trip the old section verbatim until the owner and policies have been committed.
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Legacy { get; init; }
}
