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

    public static EmbeddedServerAccount Initialize(ServerDbContext db, ConfigBase config)
    {
        (string UserName, string Password)? generated = null;
        var created = ServerAccountInitializer.InitializeIfMissing(db, () =>
        {
            // ServerConfig supplies admin/admin even when no credentials have ever been saved.
            var section = config.GetNode(ServerConfig.ConfigKey)?.AsObject();
            var legacy = section?.Deserialize<ServerConfig>() ?? new ServerConfig();
            var settings = new AppSettings
            {
                MaxSavedHistoryCount = legacy.MaxHistoryCount,
                HistoryRetentionMinutes = legacy.HistoryRetentionMinutes,
                ProtectTaggedRecords = legacy.ProtectTaggedRecords,
                ProtectTitledRecords = legacy.ProtectTitledRecords
            };

            var hasName = section?.ContainsKey(nameof(ServerConfig.UserName)) == true;
            var hasPassword = section?.ContainsKey(nameof(ServerConfig.Password)) == true;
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
