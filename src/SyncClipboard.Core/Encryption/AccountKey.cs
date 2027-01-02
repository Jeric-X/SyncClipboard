using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncClipboard.Core.Encryption;

// Local metadata lives with the saved account, outside the editable adapter settings.
// Keep the UUID even when the user declines automatic access, so deletion can be retried.
internal sealed record AccountKey(Guid Id, bool Stored = false, bool AutoRead = false)
{
    internal const string Property = "EncryptionKey";
    internal string VaultId => Id.ToString("D");
    internal static AccountKey Create() => new(Guid.NewGuid());

    internal static AccountKey? Read(JsonNode? account)
    {
        if (account?[Property] is not { } metadata)
            return null;
        try
        {
            var key = metadata.Deserialize<AccountKey>();
            return key?.Id == Guid.Empty ? null : key;
        }
        catch (JsonException ex)
        {
            AppCore.TryGetCurrent()?.Logger.Write($"Invalid local encryption key reference: {ex.GetType().Name}");
            return null;
        }
    }

    internal static AccountKey? Read(ConfigBase config, AccountConfig account) =>
        Read(config.GetNode(AccountConfig.SavedAccountsConfigKey)?[account.AccountType]?[account.AccountId]);

    internal void Save(ConfigBase config, AccountConfig account)
    {
        if (!config.UpdateNode(AccountConfig.SavedAccountsConfigKey, accounts =>
        {
            var current = accounts[account.AccountType]?[account.AccountId];
            if (current is null || Read(current)?.Id != Id)
                return false;
            current[Property] = JsonSerializer.SerializeToNode(this);
            return true;
        }, notify: false))
            throw new IOException("Unable to save the account key reference.");
    }
}
