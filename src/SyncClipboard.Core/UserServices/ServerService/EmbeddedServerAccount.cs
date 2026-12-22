using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Text.Json;

namespace SyncClipboard.Core.UserServices.ServerService;

internal enum EmbeddedAccountOrigin { Existing, Migrated, Generated }

internal sealed class EmbeddedServerAccount
{
    private (string UserName, string Password)? _generated;
    private readonly Lock _gate = new();

    private EmbeddedServerAccount(EmbeddedAccountOrigin origin, (string, string)? generated = null)
    {
        Origin = origin;
        _generated = generated;
    }

    public EmbeddedAccountOrigin Origin { get; }

    public (string UserName, string Password)? TakeCredentials()
    {
        lock (_gate)
        {
            var credentials = _generated;
            _generated = null;
            return credentials;
        }
    }

    private sealed record LegacySettings
    {
        public string UserName { get; init; } = "admin";
        public string? Password { get; init; }
        public bool ProtectTaggedRecords { get; init; } = true;
        public bool ProtectTitledRecords { get; init; } = true;
        public uint MaxHistoryCount { get; init; } = 1000;
        public uint HistoryRetentionMinutes { get; init; }
    }

    public static void ClearLegacySettings(ConfigBase config)
    {
        // Re-read after migration to preserve any host edits made while the database was opening.
        var current = config.GetConfig<ServerConfig>();
        if (current.Legacy is null)
            return;

        var removed = false;
        foreach (var key in new[] { "UserName", "Password", "MaxHistoryCount", "HistoryRetentionMinutes",
            "ProtectTaggedRecords", "ProtectTitledRecords" })
            removed |= current.Legacy.Remove(key);

        if (!removed)
            return;

        config.SetConfig(current);
        if (config.GetConfig<ServerConfig>().Legacy?.ContainsKey("Password") == true)
            throw new IOException("Failed to remove the old server password.");
    }

    public static EmbeddedServerAccount Initialize(ServerDbContext db, ServerConfig config)
    {
        (string UserName, string Password)? generated = null;
        var created = ServerAccountInitializer.InitializeIfMissing(db, () =>
        {
            var section = config.Legacy;
            var legacy = JsonSerializer.SerializeToElement(section).Deserialize<LegacySettings>() ?? new LegacySettings();
            var settings = new AppSettings
            {
                MaxSavedHistoryCount = legacy.MaxHistoryCount,
                HistoryRetentionMinutes = legacy.HistoryRetentionMinutes,
                ProtectTaggedRecords = legacy.ProtectTaggedRecords,
                ProtectTitledRecords = legacy.ProtectTitledRecords
            };

            var hasName = section?.ContainsKey(nameof(LegacySettings.UserName)) == true;
            var hasPassword = section?.ContainsKey(nameof(LegacySettings.Password)) == true;
            if (!hasName && !hasPassword)
            {
                generated = ServerAccountInitializer.GenerateCredentials();
                return (generated.Value.UserName, generated.Value.Password, settings, false);
            }

            if (!hasPassword || string.IsNullOrWhiteSpace(legacy.Password) ||
                string.IsNullOrWhiteSpace(legacy.UserName) || legacy.UserName.Contains(':'))
                throw new InvalidDataException("Check the embedded server username and password in the desktop configuration.");

            return (legacy.UserName, legacy.Password, settings, true);
        });

        if (!created)
            return new(EmbeddedAccountOrigin.Existing);
        return generated is null ? new(EmbeddedAccountOrigin.Migrated) : new(EmbeddedAccountOrigin.Generated, generated);
    }
}
