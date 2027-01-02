using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncClipboard.Core.Commons;

// Local key-store flags are independent of editable adapter settings.
internal sealed record E2eeKeySettings(bool Stored = false, bool AutoRead = false)
{
    internal const string Property = "E2eeKey";

    internal static E2eeKeySettings Read(JsonNode? node)
    {
        static bool IsTrue(JsonNode? value) => value is JsonValue flag && flag.TryGetValue<bool>(out var result) && result;

        if (node is not JsonObject settings || !IsTrue(settings[nameof(Stored)]))
            return new();
        return new(true, IsTrue(settings[nameof(AutoRead)]));
    }
}

public class AccountManager
{
    public enum AccountSelectionOrigin
    {
        Automatic,
        Manual,
        External,
        Deleted,
    }

    public sealed record AccountSelectionChangedEventArgs(AccountConfig Account, AccountSelectionOrigin Origin);

    public delegate void AccountChangedHandler(AccountConfig accountConfig, object? config);
    public event AccountChangedHandler? CurrentAccountChanged;

    public event EventHandler<AccountSelectionChangedEventArgs>? AccountSelectionChanged;

    public delegate void SavedAccountsChangedHandler(IEnumerable<DisplayedAccountConfig> newAccounts);
    public event SavedAccountsChangedHandler? SavedAccountsChanged;

    private AccountConfig? _accountConfig;
    private object? _currentAccount;
    private List<DisplayedAccountConfig> _lastSavedAccounts = [];

    private readonly IReadOnlyList<AdapterConfigRegistration> _registeredConfigTypes =
        AccountConfigRegistry.Configurations;
    private readonly ConfigManager _configManager;
    private readonly ILogger _logger;

    public AccountManager(ConfigManager configManager, ILogger logger)
    {
        _configManager = configManager;
        _logger = logger;

        OnAccountConfigChanged();
        _configManager.ConfigChanged += OnAccountConfigChanged;
    }

    public Type? GetRegisteredType(string typeName)
    {
        return _registeredConfigTypes
            .FirstOrDefault(config => config.TypeName == typeName)?
            .ConfigType;
    }

    public object? GetConfig(string type, string accountId)
    {
        var accountsNode = _configManager.GetNode(AccountConfig.SavedAccountsConfigKey);
        if (accountsNode is null)
            return null;

        var typeAccounts = accountsNode[type];
        if (typeAccounts is null)
            return null;

        var accountNode = typeAccounts[accountId];
        if (accountNode is null)
            return null;

        var registeredType = GetRegisteredType(type);
        return registeredType is null ? null : accountNode.Deserialize(registeredType);
    }

    public void SetConfig(string accountId, string type, object config)
    {
        var registeredType = GetRegisteredType(type) ?? throw new ArgumentException($"Type '{type}' is not registered.", nameof(type));
        if (!IsValidId(accountId))
            throw new ArgumentException("Expected a non-empty account UUID.", nameof(accountId));

        var saved = JsonSerializer.SerializeToNode(config, registeredType)!.AsObject();
        _configManager.UpdateNode(AccountConfig.SavedAccountsConfigKey, accounts =>
        {
            accounts[type] ??= new JsonObject();
            var key = E2eeKeySettings.Read(accounts[type]![accountId]?[E2eeKeySettings.Property]);
            saved[E2eeKeySettings.Property] = JsonSerializer.SerializeToNode(key);
            accounts[type]![accountId] = saved;
            return true;
        }, notify: true);
    }

    // Keep the public instance signature used by existing account creation flows.
#pragma warning disable IDE0060, CA1822
    public string CreateAccountId(string type) => Guid.NewGuid().ToString("D");
#pragma warning restore IDE0060, CA1822

    internal static bool IsValidId(string id) =>
        Guid.TryParseExact(id, "D", out var uuid) && uuid != Guid.Empty && id == uuid.ToString("D");

    internal E2eeKeySettings? GetE2eeKey(AccountConfig account)
    {
        if (!IsValidId(account.AccountId))
            return null;
        var saved = _configManager.GetNode(AccountConfig.SavedAccountsConfigKey)?[account.AccountType]?[account.AccountId];
        return saved is null ? null : E2eeKeySettings.Read(saved[E2eeKeySettings.Property]);
    }

    internal void SetE2eeKey(AccountConfig account, E2eeKeySettings key)
    {
        var updated = _configManager.UpdateNode(AccountConfig.SavedAccountsConfigKey, accounts =>
        {
            if (!IsValidId(account.AccountId) || accounts[account.AccountType]?[account.AccountId] is not JsonObject current)
                return false;
            current[E2eeKeySettings.Property] = JsonSerializer.SerializeToNode(key);
            return true;
        }, notify: false);
        if (!updated)
            throw new IOException("Unable to save the account's E2EE key settings.");
    }

    public void SelectAccount(AccountConfig accountConfig, AccountSelectionOrigin origin)
    {
        if (accountConfig.Equals(_accountConfig))
        {
            return;
        }

        var account = GetConfig(accountConfig.AccountType, accountConfig.AccountId);
        _accountConfig = accountConfig;
        _currentAccount = account;
        _configManager.SetConfig(accountConfig);

        if (!accountConfig.Equals(_configManager.GetConfig<AccountConfig>()))
        {
            return;
        }

        NotifyCurrentAccountChanged(accountConfig, account);
        AccountSelectionChanged?.Invoke(this, new(accountConfig, origin));
    }

    private void OnAccountConfigChanged()
    {
        var accountConfig = _configManager.GetConfig<AccountConfig>();
        var account = GetConfig(accountConfig.AccountType, accountConfig.AccountId);

        if (!accountConfig.Equals(_accountConfig))
        {
            _accountConfig = accountConfig;
            _currentAccount = account;
            NotifyCurrentAccountChanged(accountConfig, account);
            AccountSelectionChanged?.Invoke(this, new(accountConfig, AccountSelectionOrigin.External));
        }
        else if (!Equals(account, _currentAccount))
        {
            _currentAccount = account;
            NotifyCurrentAccountChanged(accountConfig, account);
        }

        var currentAccounts = GetSavedAccounts().ToList();
        bool changed = _lastSavedAccounts.Count != currentAccounts.Count || !_lastSavedAccounts.SequenceEqual(currentAccounts);
        if (changed)
        {
            _lastSavedAccounts = currentAccounts;
            SavedAccountsChanged?.Invoke(currentAccounts);
        }
    }

    private void NotifyCurrentAccountChanged(AccountConfig accountConfig, object? account)
    {
        if (account is null)
        {
            CurrentAccountChanged?.Invoke(accountConfig, null);
        }
        else
        {
            CurrentAccountChanged?.Invoke(accountConfig, account);
        }
    }

    public IEnumerable<DisplayedAccountConfig> GetSavedAccounts()
    {
        var accountsNode = _configManager.GetNode(AccountConfig.SavedAccountsConfigKey);
        if (accountsNode is null)
            yield break;

        foreach (var typeKvp in accountsNode.AsObject())
        {
            var accountType = typeKvp.Key;
            var typeAccounts = typeKvp.Value;

            if (typeAccounts is null)
                continue;

            foreach (var accountKvp in typeAccounts.AsObject())
            {
                var accountId = accountKvp.Key;
                var displayName = GetAccountDisplayName(accountType, accountId, accountKvp.Value);
                yield return new DisplayedAccountConfig
                {
                    AccountId = accountId,
                    AccountType = accountType,
                    DisplayName = displayName
                };
            }
        }
    }

    private string GetAccountDisplayName(string accountType, string accountId, JsonNode? configNode)
    {
        try
        {
            var configType = GetRegisteredType(accountType);
            if (configType is null || configNode is null)
            {
                return $"{accountId} - {accountType}";
            }

            var config = configNode.Deserialize(configType);
            if (config is null)
            {
                return $"{accountId} - {accountType}";
            }

            if (config is IAdapterConfig adapterConfig)
            {
                if (!string.IsNullOrWhiteSpace(adapterConfig.CustomName))
                    return adapterConfig.CustomName;

                var identify = adapterConfig.NameSuggestion;
                if (!string.IsNullOrWhiteSpace(identify))
                    return identify;
            }

            return $"{accountId} - {accountType}";
        }
        catch (Exception ex)
        {
            _logger.Write($"Error getting account display name: {ex.Message}");
            return $"{accountId} - {accountType}";
        }
    }

    /// <summary>
    /// 删除账户配置
    /// </summary>
    /// <param name="accountType">账户类型</param>
    /// <param name="accountId">账户ID</param>
    /// <returns>是否成功删除</returns>
    public bool RemoveConfig(string accountType, string accountId)
    {
        try
        {
            var accountsNode = _configManager.GetNode(AccountConfig.SavedAccountsConfigKey);
            if (accountsNode is null)
                return false;

            var typeAccounts = accountsNode[accountType];
            if (typeAccounts is null)
                return false;

            var typeAccountsObj = typeAccounts.AsObject();
            if (!typeAccountsObj.ContainsKey(accountId))
                return false;

            typeAccountsObj.Remove(accountId);

            if (typeAccountsObj.Count == 0)
            {
                accountsNode.AsObject().Remove(accountType);
            }

            _configManager.SetNode(AccountConfig.SavedAccountsConfigKey, accountsNode);

            if (_accountConfig?.AccountType == accountType && _accountConfig?.AccountId == accountId)
            {
                var emptyConfig = new AccountConfig { AccountId = string.Empty, AccountType = string.Empty };
                SelectAccount(emptyConfig, AccountSelectionOrigin.Deleted);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.Write($"Error removing account config: {ex.Message}");
            return false;
        }
    }
}
