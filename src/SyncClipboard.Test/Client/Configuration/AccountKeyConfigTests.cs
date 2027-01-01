using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using System.Text.Json.Nodes;

namespace SyncClipboard.Test.Client.Configuration;

[TestClass]
public sealed class AccountKeyConfigTests
{
    private const string Type = OfficialConfig.ConfigTypeName;
    private static readonly string[] MetadataFields = ["Id", "Stored", "AutoRead"];
    private readonly AccountConfig _account = new() { AccountType = Type, AccountId = "1" };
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

    [TestMethod]
    public void IdenticalAccounts_KeepIndependentReferencesAcrossEditsAndReload()
    {
        var original = new OfficialConfig { CustomName = "Office", UserName = "user", RemoteURL = "https://example.org" };
        _accounts.SetConfig(_account.AccountId, Type, original);
        var other = _account with { AccountId = _accounts.CreateAccountId(Type) };
        _accounts.SetConfig(other.AccountId, Type, original);
        var first = AccountKey.Read(_config, _account)!;
        var second = AccountKey.Read(_config, other)!;
        Assert.AreNotEqual(Guid.Empty, first.Id);
        Assert.AreNotEqual(first.Id, second.Id);
        Assert.IsFalse(first.Stored);
        Assert.IsFalse(first.AutoRead);

        var edited = original with { CustomName = "Home", UserName = "renamed", RemoteURL = "https://example.net" };
        var remembered = first with { Stored = true, AutoRead = true };
        remembered.Save(_config, _account);
        _accounts.SetConfig(_account.AccountId, Type, edited);
        _config.Reload();

        Assert.AreEqual(edited, _accounts.GetConfig(Type, _account.AccountId));
        Assert.AreEqual(remembered, AccountKey.Read(_config, _account));
        Assert.AreEqual(second, AccountKey.Read(_config, other));
        var saved = _config.GetNode(AccountConfig.SavedAccountsConfigKey)![Type]![_account.AccountId]!;
        var metadata = saved["EncryptionKey"]!.AsObject();
        CollectionAssert.AreEquivalent(MetadataFields, metadata.Select(p => p.Key).ToArray());
        Assert.AreEqual(remembered.VaultId, metadata["Id"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("not-a-uuid")]
    [DataRow("00000000-0000-0000-0000-000000000000")]
    public void MissingOrInvalidReference_IsIgnoredAndReplacedOnSave(string? id)
    {
        var account = new OfficialConfig { CustomName = "Office" };
        _accounts.SetConfig(_account.AccountId, Type, account);
        var stale = AccountKey.Read(_config, _account)! with { Stored = true, AutoRead = true };
        var root = JsonNode.Parse(File.ReadAllText(_config.Path))!;
        var saved = root[AccountConfig.SavedAccountsConfigKey]![Type]![_account.AccountId]!.AsObject();
        if (id is null)
            saved.Remove("EncryptionKey");
        else
            saved["EncryptionKey"] = new JsonObject { ["Id"] = id, ["Stored"] = true, ["AutoRead"] = true };
        File.WriteAllText(_config.Path, root.ToJsonString());
        _config.Reload();

        Assert.IsNull(AccountKey.Read(_config, _account));
        _accounts.SetConfig(_account.AccountId, Type, account);
        var replacement = AccountKey.Read(_config, _account)!;
        Assert.AreNotEqual(Guid.Empty, replacement.Id);
        Assert.AreNotEqual(stale.Id, replacement.Id);
        Assert.IsFalse(replacement.Stored);
        Assert.IsFalse(replacement.AutoRead);
        Assert.ThrowsExactly<IOException>(() => stale.Save(_config, _account));
        _config.Reload();
        Assert.AreEqual(replacement, AccountKey.Read(_config, _account));
    }

    [TestMethod]
    public void InterleavedAccountAndKeyUpdates_OnlyNotifyForChangedAccountSettings()
    {
        var original = new OfficialConfig { CustomName = "A" };
        _accounts.SetConfig(_account.AccountId, Type, original);
        _accounts.SelectAccount(_account, AccountManager.AccountSelectionOrigin.Manual);
        var changes = new List<object?>();
        _accounts.CurrentAccountChanged += (_, account) => changes.Add(account);
        var edited = original with { CustomName = "B" };
        var key = AccountKey.Read(_config, _account)! with { Stored = true, AutoRead = true };
        key.Save(_config, _account);
        Assert.IsEmpty(changes);

        _accounts.SetConfig(_account.AccountId, Type, edited);
        Assert.AreEqual(edited, changes.Single());
        Assert.AreEqual(key, AccountKey.Read(_config, _account));
        var manual = key with { AutoRead = false };
        manual.Save(_config, _account);
        _config.Reload();

        Assert.HasCount(1, changes);
        Assert.AreEqual(edited, _accounts.GetConfig(Type, _account.AccountId));
        Assert.AreEqual(manual, AccountKey.Read(_config, _account));
    }
}
