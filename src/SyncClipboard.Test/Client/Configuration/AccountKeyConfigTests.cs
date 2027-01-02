using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Commons.ConfigMigration;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using System.Text.Json.Nodes;

namespace SyncClipboard.Test.Client.Configuration;

[TestClass]
public sealed class AccountKeyConfigTests
{
    private const string Type = OfficialConfig.ConfigTypeName;
    private static readonly string[] MetadataFields = ["Stored", "AutoRead"];
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("account-key-");
    private readonly ConfigurationTestServices _services = new();
    private readonly ConfigManager _config;
    private readonly AccountManager _accounts;

    public AccountKeyConfigTests()
    {
        _config = new ConfigManager(Path.Combine(_directory.FullName, "SyncClipboard.json"), _services.Upgrader);
        _accounts = new AccountManager(_config, Mock.Of<ILogger>());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _services.Dispose();
        _directory.Delete(recursive: true);
    }

    private AccountConfig AddAccount(OfficialConfig settings)
    {
        var account = new AccountConfig { AccountType = Type, AccountId = _accounts.CreateAccountId(Type) };
        _accounts.SetConfig(account.AccountId, Type, settings);
        return account;
    }

    private static void AssertAccountId(string value)
    {
        Assert.IsTrue(Guid.TryParseExact(value, "D", out var uuid));
        Assert.AreNotEqual(Guid.Empty, uuid);
        Assert.AreEqual(uuid.ToString("D"), value);
    }

    [TestMethod]
    public void IdenticalAccounts_KeepIndependentKeysAcrossEditsAndReload()
    {
        var original = new OfficialConfig { CustomName = "Office", UserName = "user", RemoteURL = "https://example.org" };
        var first = AddAccount(original);
        var other = AddAccount(original);
        AssertAccountId(first.AccountId);
        AssertAccountId(other.AccountId);
        Assert.AreNotEqual(first.AccountId, other.AccountId);

        var edited = original with { CustomName = "Home", UserName = "renamed", RemoteURL = "https://example.net" };
        var remembered = new E2eeKeySettings(Stored: true, AutoRead: true);
        _accounts.SetE2eeKey(first, remembered);
        _accounts.SetConfig(first.AccountId, Type, edited);
        _config.Reload();

        Assert.AreEqual(edited, _accounts.GetConfig(Type, first.AccountId));
        Assert.AreEqual(remembered, _accounts.GetE2eeKey(first));
        Assert.AreEqual(new E2eeKeySettings(), _accounts.GetE2eeKey(other));
        var saved = _config.GetNode(AccountConfig.SavedAccountsConfigKey)![Type]![first.AccountId]!;
        CollectionAssert.AreEquivalent(MetadataFields, saved["E2eeKey"]!.AsObject().Select(p => p.Key).ToArray());
    }

    [TestMethod]
    public void Upgrade_AssignsIndependentAccountIdsAndRemapsAllSelectionsByType()
    {
        const string original = """
            {
              "ConfigVersion": 3,
              "SavedAccounts": {
                "SyncClipboard": { "1": { "CustomName": "Office", "FutureSetting": 42 } },
                "WebDAV": { "1": { "CustomName": "Home" } }
              },
              "Account": { "AccountType": "WebDAV", "AccountId": "1" },
              "NetworkAccountSwitch": {
                "DefaultAccount": { "AccountType": "SyncClipboard", "AccountId": "1" },
                "Rules": [
                  { "Name": "A", "TargetAccount": { "AccountType": "SyncClipboard", "AccountId": "1" } },
                  { "Name": "B", "TargetAccount": { "AccountType": "WebDAV", "AccountId": "1" } },
                  { "Name": "C", "TargetAccount": { "AccountType": "WebDAV", "AccountId": "2" } }
                ]
              }
            }
            """;
        File.WriteAllText(_config.Path, original);
        _config.Reload();

        var selected = _config.GetConfig<AccountConfig>();
        var network = _config.GetConfig<NetworkAccountSwitchConfig>();
        var office = network.DefaultAccount;
        AssertAccountId(selected.AccountId);
        AssertAccountId(office.AccountId);
        Assert.AreEqual(new E2eeKeySettings(), _accounts.GetE2eeKey(selected));
        Assert.AreEqual(new E2eeKeySettings(), _accounts.GetE2eeKey(office));
        Assert.AreNotEqual(selected.AccountId, office.AccountId);
        Assert.AreEqual(office, network.Rules[0].TargetAccount);
        Assert.AreEqual(selected, network.Rules[1].TargetAccount);
        Assert.IsNull(_accounts.GetE2eeKey(network.Rules[2].TargetAccount));
        var accounts = _config.GetNode(AccountConfig.SavedAccountsConfigKey)!;
        Assert.AreEqual("Home", accounts["WebDAV"]![selected.AccountId]!["CustomName"]!.GetValue<string>());
        Assert.AreEqual(42, accounts[Type]![office.AccountId]!["FutureSetting"]!.GetValue<int>());

        var upgraded = File.ReadAllText(_config.Path);
        _config.Reload();
        Assert.AreEqual(upgraded, File.ReadAllText(_config.Path));
        var backup = Directory.GetFiles(Path.Combine(_directory.FullName, "config_backup"), "*.json").Single();
        Assert.AreEqual(original, File.ReadAllText(backup));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    public void Upgrade_InvalidAdapterSettingsReportOriginalAccountId(int version)
    {
        var original = $$"""
            {
              "ConfigVersion": {{version}},
              "SavedAccounts": { "WebDAV": { "1": { "RemoteURL": null } } }
            }
            """;
        File.WriteAllText(_config.Path, original);

        var error = Assert.ThrowsExactly<SyncClipboardConfigUpgradeException>(_config.Reload);
        Assert.Contains("'SavedAccounts.WebDAV.1'", error.Message);
        Assert.AreEqual(AccountConfig.SavedAccountsConfigKey, error.RecoverableSectionKey);
        Assert.AreEqual(original, File.ReadAllText(_config.Path));
    }

    [TestMethod]
    [DataRow("1")]
    [DataRow("38BFE4AF-74F5-4981-8BD7-9606B191D375")]
    [DataRow("00000000-0000-0000-0000-000000000000")]
    [DataRow(" 38bfe4af-74f5-4981-8bd7-9606b191d375")]
    public void InvalidAccountId_RejectsSaveAndAllowsSectionRecoveryOnReload(string id)
    {
        var settings = new OfficialConfig { CustomName = "Office" };
        var account = AddAccount(settings);
        Assert.ThrowsExactly<ArgumentException>(() => _accounts.SetConfig(id, Type, settings));

        var root = JsonNode.Parse(File.ReadAllText(_config.Path))!;
        root[AccountConfig.SavedAccountsConfigKey]![Type] = new JsonObject { [id] = new JsonObject() };
        root["Unrelated"] = 42;
        var invalid = root.ToJsonString();
        File.WriteAllText(_config.Path, invalid);

        var error = Assert.ThrowsExactly<SyncClipboardConfigUpgradeException>(_config.Reload);
        Assert.Contains($"SavedAccounts.{Type}.{id}", error.Message);
        Assert.AreEqual(AccountConfig.SavedAccountsConfigKey, error.RecoverableSectionKey);
        Assert.AreEqual(invalid, File.ReadAllText(_config.Path));

        Assert.IsTrue(_config.RestoreCurrentConfig(error.RecoverableSectionKey));
        _config.Reload();
        Assert.AreEqual(settings, _accounts.GetConfig(Type, account.AccountId));
        Assert.AreEqual(42, _config.GetNode("Unrelated")!.GetValue<int>());
    }

    [TestMethod]
    public void RecreatedAccount_RejectsLateKeyWritesForDeletedAccount()
    {
        var original = new OfficialConfig { CustomName = "Office" };
        var first = AddAccount(original);
        Assert.IsTrue(_accounts.RemoveConfig(Type, first.AccountId));
        var other = AddAccount(original);
        Assert.AreNotEqual(first.AccountId, other.AccountId);
        Assert.ThrowsExactly<IOException>(() => _accounts.SetE2eeKey(first, new(Stored: true, AutoRead: true)));
        Assert.AreEqual(new E2eeKeySettings(), _accounts.GetE2eeKey(other));
    }

    [TestMethod]
    public void InterleavedAccountAndKeyUpdates_OnlyNotifyForChangedAccountSettings()
    {
        var original = new OfficialConfig { CustomName = "A" };
        var account = AddAccount(original);
        _accounts.SelectAccount(account, AccountManager.AccountSelectionOrigin.Manual);
        var changes = new List<object?>();
        _accounts.CurrentAccountChanged += (_, account) => changes.Add(account);
        var edited = original with { CustomName = "B" };
        var key = new E2eeKeySettings(Stored: true, AutoRead: true);
        _accounts.SetE2eeKey(account, key);
        Assert.IsEmpty(changes);

        _accounts.SetConfig(account.AccountId, Type, edited);
        Assert.AreEqual(edited, changes.Single());
        Assert.AreEqual(key, _accounts.GetE2eeKey(account));
        var manual = key with { AutoRead = false };
        _accounts.SetE2eeKey(account, manual);
        _config.Reload();

        Assert.HasCount(1, changes);
        Assert.AreEqual(edited, _accounts.GetConfig(Type, account.AccountId));
        Assert.AreEqual(manual, _accounts.GetE2eeKey(account));
    }
}
