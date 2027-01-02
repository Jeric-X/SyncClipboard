using SyncClipboard.Core.Models.UserConfigs;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncClipboard.Core.Commons.ConfigMigration;

public sealed class SyncClipboardConfigMigrationV3ToV4 : ISyncClipboardConfigMigration
{
    public int FromVersion => 3;
    public int ToVersion => 4;

    public void Migrate(JsonObject root)
    {
        if (root[AccountConfig.SavedAccountsConfigKey] is not JsonObject savedAccounts)
            return;

        ConfigManager.ValidateSavedAccounts(root, validateIds: false);
        Dictionary<(string Type, string Id), string> ids = [];
        foreach (var (type, group) in savedAccounts)
        {
            if (group is not JsonObject accounts)
                continue;

            // Detach every node first so a renamed account cannot replace another old entry.
            var entries = accounts.ToArray();
            accounts.Clear();
            foreach (var (oldId, node) in entries)
            {
                if (node is not JsonObject account)
                    throw new SyncClipboardConfigUpgradeException(
                        $"Invalid account '{AccountConfig.SavedAccountsConfigKey}.{type}.{oldId}'.",
                        AccountConfig.SavedAccountsConfigKey);

                var newId = Guid.NewGuid().ToString("D");
                ids[(type, oldId)] = newId;
                account[E2eeKeySettings.Property] = JsonSerializer.SerializeToNode(new E2eeKeySettings());
                accounts[newId] = account;
            }
        }

        UpdateReference(root[AccountConfig.ConfigKey]);
        if (root[NetworkAccountSwitchConfig.ConfigKey] is JsonObject network)
        {
            UpdateReference(network[nameof(NetworkAccountSwitchConfig.DefaultAccount)]);
            if (network[nameof(NetworkAccountSwitchConfig.Rules)] is JsonArray rules)
            {
                foreach (var rule in rules.OfType<JsonObject>())
                    UpdateReference(rule[nameof(NetworkAccountSwitchRule.TargetAccount)]);
            }
        }

        void UpdateReference(JsonNode? node)
        {
            if (node is not JsonObject reference ||
                ReadString(reference[nameof(AccountConfig.AccountType)]) is not { Length: > 0 } type ||
                ReadString(reference[nameof(AccountConfig.AccountId)]) is not { Length: > 0 } oldId)
                return;

            if (ids.TryGetValue((type, oldId), out var newId))
                reference[nameof(AccountConfig.AccountId)] = newId;
        }
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
