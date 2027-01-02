using System.Text.Json;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared;

namespace SyncClipboard.Test.Shared.Encryption;

[TestClass]
public sealed class EncryptionModeContractTests
{
    private const string Salt = "AAECAwQFBgcICQoLDA0ODw==";
    private static readonly string Check = "sc1." + Convert.ToBase64String(new byte[55]);

    [TestMethod]
    public void Mode_RejectsMissingEnabled()
    {
        Assert.ThrowsExactly<JsonException>(() =>
            JsonSerializer.Deserialize<EncryptionMode>("""{"version":1}""", JsonSerializerOptions.Web));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public void ModeWithoutVerifier_PreservesExplicitState(bool enabled, bool pending)
    {
        var json = JsonSerializer.SerializeToElement(new { enabled, pending });
        var mode = json.Deserialize<EncryptionMode>(JsonSerializerOptions.Web);
        Assert.IsNotNull(mode);
        Assert.AreEqual(new EncryptionMode(enabled, Pending: pending), mode);
        Assert.IsTrue(mode.HasValidParameters());
    }

    [TestMethod]
    public void InitializedMode_RoundTripsParameters()
    {
        var mode = new EncryptionMode(true, Check, Salt: Salt);
        var parameters = JsonSerializer.SerializeToElement(mode, JsonSerializerOptions.Web);
        Assert.IsTrue(parameters.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(1, parameters.GetProperty("version").GetInt32());
        Assert.AreEqual(Salt, parameters.GetProperty("salt").GetString());
        Assert.AreEqual(Check, parameters.GetProperty("check").GetString());

        var restored = parameters.Deserialize<EncryptionMode>(JsonSerializerOptions.Web);
        Assert.IsNotNull(restored);
        Assert.AreEqual(mode, restored);
        Assert.IsTrue(restored.HasValidParameters());
        Assert.IsTrue(EncryptionMode.IsValidCheck(restored.Check));
    }

    [TestMethod]
    public void Parameters_RejectUnsupportedVersionOrInconsistentVerifier()
    {
        Assert.IsFalse(new EncryptionMode(Version: 2).HasValidParameters());
        Assert.IsFalse(new EncryptionMode(false, Check, Salt: Salt).HasValidParameters());
        Assert.IsFalse(new EncryptionMode(true, Check).HasValidParameters());
        Assert.IsFalse(new EncryptionMode(true, Salt: Salt).HasValidParameters());
    }

    [TestMethod]
    [DataRow("AAECAwQFBgcICQoLDA0O")]
    [DataRow("AAECAwQFBgcICQoLDA0ODw==\n")]
    [DataRow("AAECAwQFBgcICQoLDA0ODx==")]
    public void Parameters_RejectIncorrectLengthOrNonCanonicalSalt(string salt)
    {
        Assert.IsFalse(new EncryptionMode(true, Check, Salt: salt).HasValidParameters());
    }

    [TestMethod]
    public void DamagedCheck_IsDistinguishableFromInvalidParameters()
    {
        var mode = new EncryptionMode(true, Check[..^4], Salt: Salt);
        Assert.IsTrue(mode.HasValidParameters());
        Assert.IsFalse(EncryptionMode.IsValidCheck(mode.Check));
    }

    [TestMethod]
    public void HistoryRecord_PreservesEncryptedMetadataBeyondPlaintextLimits()
    {
        var ciphertext = "sc1." + Convert.ToBase64String(new byte[256]);
        var record = new HistoryRecordDto { Tags = [ciphertext], Title = ciphertext };
        var entity = record.ToEntity("user", encrypted: true);
        Assert.AreEqual(ciphertext, entity.Title);
        Assert.AreEqual(ciphertext, entity.Tags?.Single());
    }
}
