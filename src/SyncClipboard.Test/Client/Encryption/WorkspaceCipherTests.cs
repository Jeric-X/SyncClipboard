using SyncClipboard.Core.Encryption;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Test.Client.Encryption;

[TestClass]
public sealed class WorkspaceCipherTests
{
    private static readonly EncryptionMode Mode = new(true,
        "sc1.AAECAwQFBgcICQoLDA0ODxAREhMUFRYXRcZcwrUZ1cj43kBDttrOObNPaZR9HbBFCbt+VD6tYQ==",
        Salt: "wazGqg57b/8BQsmfXkyJ1Q==");
    private static readonly byte[] Root = Convert.FromHexString("90A97697499EF1E6E4A00D9F5C56240180E6665F507CCDEE0E158219F785BEE2");

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    public async Task V1_Argon2id_Hkdf_Check_And_ContentId_Interoperate()
    {
        // Independent fixture generated with libsodium and Python hashlib/HMAC. Nonce = bytes 0..23.
        var key = WorkspaceCipher.DeriveRoot("clipboard-测试🔐", Mode);
        CollectionAssert.AreEqual(Root, key);
        using var cipher = new WorkspaceCipher(Mode, key);
        cipher.VerifyCheck();
        Assert.IsTrue(EncryptionMode.IsValidCheck(cipher.CreateCheck()));
        var text = await new TextProfile("Hello 世界").ToProfileDto(Token);
        Assert.AreEqual("F9EE33251CF10609438A970E628EB9977D8B327715A426427EB934F1CB081354", cipher.RemoteHash(text.Hash));
        using var wrongKey = new WorkspaceCipher(Mode, new byte[32]);
        Assert.IsTrue(EncryptionMode.IsValidCheck(Mode.Check));
        Assert.ThrowsExactly<CryptographicException>(wrongKey.VerifyCheck);
    }

    [TestMethod]
    public void Check_RejectsMalformedPublicVerificationData()
    {
        var check = Mode.Check!;
        Assert.IsFalse(EncryptionMode.IsValidCheck("sc2." + check[4..]));
        Assert.IsFalse(EncryptionMode.IsValidCheck("sc1.!" + check[5..]));
        Assert.IsFalse(EncryptionMode.IsValidCheck(check[..^4]));
        Assert.IsFalse(EncryptionMode.IsValidCheck(check + "\n"));
    }

    [TestMethod]
    public async Task Text_StableIdentity_RandomCiphertext_IndependentAuthenticatedAttributes()
    {
        using var alice = new WorkspaceCipher(Mode, Root);
        using var bob = new WorkspaceCipher(Mode, Root);
        var text = await new TextProfile("private content").ToProfileDto(Token);
        using var a = await alice.SealAsync(text, null, Token);
        using var b = await bob.SealAsync(text, null, Token);
        Assert.AreEqual(a.Profile.Hash, b.Profile.Hash);
        Assert.AreNotEqual(a.Profile.Text, b.Profile.Text);
        Assert.AreEqual(text, bob.Open(a.Profile));
        Assert.ThrowsExactly<CryptographicException>(() => bob.Open(a.Profile with { Hash = new string('A', 64) }));
        Assert.ThrowsExactly<CryptographicException>(() => bob.Open(a.Profile with { Type = ProfileType.File }));
        Assert.ThrowsExactly<CryptographicException>(() => bob.Open(a.Profile with { HasData = true }));
        Assert.ThrowsExactly<CryptographicException>(() => bob.Open(a.Profile with { Size = text.Size + 1 }));
        Assert.ThrowsExactly<CryptographicException>(() => bob.Open(a.Profile with { Size = null }));
        var original = new HistoryRecordDto
        {
            Type = text.Type,
            Hash = text.Hash,
            Text = text.Text,
            Title = "private title",
            Tags = ["private tag", "private tag"]
        };
        var wire = alice.Seal(original, a.Profile);
        var json = JsonSerializer.Serialize(wire);
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain(text.Hash, json);
        var record = bob.Open(wire);
        Assert.AreEqual(original.Title, record.Title);
        Assert.AreEqual("private tag", record.Tags!.Single());
        var edits = new HistoryRecordUpdateDto { Tags = [], Title = "" };
        var cleared = bob.Attributes(text.Type, wire.Hash, edits, true);
        Assert.IsEmpty(cleared.Tags!);
        Assert.AreEqual("", cleared.Title);
        Assert.IsNull(alice.Attributes(text.Type, wire.Hash, new(), true).Title);
        wire.Title = wire.Tags!.Single();
        Assert.ThrowsExactly<CryptographicException>(() => bob.Open(wire));
    }

    [TestMethod]
    [DataRow("report:2026.txt")]
    [DataRow("")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("folder/name")]
    [DataRow("folder\\name")]
    [DataRow("file\0name")]
    public void FileName_IsAuthenticatedIndependentlyOfTheDestinationFileSystem(string name)
    {
        // A peer can send authenticated metadata even if this device cannot save the file.
        using var cipher = new WorkspaceCipher(Mode, Root);
        var digest = Convert.ToHexString(SHA256.HashData("contents"u8));
        var hash = FileProfile.CombineHash(name, digest);
        var id = cipher.RemoteHash(hash);
        var content = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Hash = hash,
            Text = name,
            DataName = name,
            TransferDataHash = digest
        });
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Root, 32, Convert.FromBase64String(Mode.Salt!),
            "SyncClipboard/v1/content"u8.ToArray());
        var record = cipher.Open(new HistoryRecordDto
        {
            Type = ProfileType.File,
            Hash = id,
            HasData = true,
            Size = 8,
            Text = Sodium.Seal(key, content, Encoding.UTF8.GetBytes($"SyncClipboard/v1/content/File/{id}/1/8/{id}.sc"))
        });

        Assert.AreEqual(name, record.Text);
        Assert.AreEqual(hash, record.Hash);
        var file = new FileProfile(null, record.Text, record.Hash);
        if (name is "" or "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            Assert.ThrowsExactly<LocalProfileDataUnavailableException>(() => file.GetTransferDataSavePath("history"));
        else
            Assert.AreEqual(name, Path.GetFileName(file.GetTransferDataSavePath("history")));
    }

    [TestMethod]
    public async Task Storage_ObjectNameAuthenticatesEachFreshStream()
    {
        using var cipher = new WorkspaceCipher(Mode, Root);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "notes.txt");
            await File.WriteAllTextAsync(path, "private", Token);
            var file = new FileProfile(path);
            var transfer = await file.PrepareTransferData(directory.FullName, Token);
            var dto = await file.ToProfileDto(Token);
            using var first = await cipher.SealAsync(dto, transfer, Token, useTransferHashName: true);
            using var next = await cipher.SealAsync(dto, transfer, Token, useTransferHashName: true);
            Assert.AreEqual(dto, cipher.Open(first.Profile));
            Assert.AreEqual(first.Profile.Hash, next.Profile.Hash);
            Assert.AreNotEqual(first.Profile.DataName, next.Profile.DataName);
            Assert.ThrowsExactly<CryptographicException>(() => cipher.Open(first.Profile with
            {
                DataName = next.Profile.DataName,
                TransferDataHash = next.Profile.TransferDataHash
            }));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task History_RejectsStreamThatDoesNotMatchTheAuthenticatedOriginalDigest()
    {
        using var cipher = new WorkspaceCipher(Mode, Root);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "report.txt");
            await File.WriteAllTextAsync(path, "original", Token);
            var file = new FileProfile(path);
            var transfer = await file.PrepareTransferData(directory.FullName, Token);
            using var upload = await cipher.SealAsync(await file.ToProfileDto(Token), transfer, Token);
            var history = cipher.Seal(new HistoryRecordDto(), upload.Profile);

            // A peer sends a valid stream and matching HTTP digest, but for different bytes.
            await File.WriteAllTextAsync(path, "modified", Token);
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Root, 32, Convert.FromBase64String(Mode.Salt!),
                "SyncClipboard/v1/attachment"u8.ToArray());
            var context = Encoding.UTF8.GetBytes($"SyncClipboard/v1/attachment/File/{history.Hash}");
            var encrypted = Path.Combine(directory.FullName, "transfer.sc");
            var (_, header) = await Sodium.TransformAsync(true, key, context, path, encrypted, Token);
            var wire = EncryptedHistory.ToProfile(history, header);
            var output = Path.Combine(directory.FullName, "destination");
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => cipher.DecryptFileAsync(wire, encrypted, output, Token));
            Assert.IsFalse(File.Exists(output));
            Assert.IsEmpty(directory.GetFiles("*.partial"));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(65535)]
    [DataRow(65536)]
    [DataRow(131073)]
    public async Task Attachment_AuthenticatedFinalBlock_NoPartialPublication(int length)
    {
        using var cipher = new WorkspaceCipher(Mode, Root);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "private.bin");
            var data = RandomNumberGenerator.GetBytes(length);
            await File.WriteAllBytesAsync(path, data, Token);
            var file = new FileProfile(path);
            var transfer = await file.PrepareTransferData(directory.FullName, Token);
            var dto = await file.ToProfileDto(Token);
            using var upload = await cipher.SealAsync(dto, transfer, Token);
            Assert.DoesNotContain("private.bin", JsonSerializer.Serialize(upload.Profile));
            var encrypted = upload.File!.Path;
            var bytes = await File.ReadAllBytesAsync(encrypted, Token);
            var header = Convert.ToHexString(SHA256.HashData(bytes));
            Assert.AreEqual(header, upload.File.Hash);
            Assert.AreEqual(header, upload.Profile.TransferDataHash);
            var history = cipher.Seal(new HistoryRecordDto(), upload.Profile);
            Assert.AreEqual(length, cipher.Open(history).Size);
            var wire = EncryptedHistory.ToProfile(history, header);
            Assert.AreEqual(transfer!.Hash, cipher.Open(wire).TransferDataHash);
            var output = Path.Combine(directory.FullName, "destination");
            Assert.AreEqual(transfer.Hash, await cipher.DecryptFileAsync(wire, encrypted, output, Token));
            CollectionAssert.AreEqual(data, await File.ReadAllBytesAsync(output, Token));
            await File.WriteAllTextAsync(output, "existing", Token);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                cipher.DecryptFileAsync(EncryptedHistory.ToProfile(history), encrypted, output, Token));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                cipher.DecryptFileAsync(wire with { TransferDataHash = transfer.Hash }, encrypted, output, Token));
            Assert.AreEqual("existing", await File.ReadAllTextAsync(output, Token));
            foreach (var invalid in new[] { bytes[..^17], bytes.Concat(new byte[] { 0 }).ToArray() })
            {
                await File.WriteAllBytesAsync(encrypted, invalid, Token);
                await Assert.ThrowsExactlyAsync<CryptographicException>(() =>
                    cipher.DecryptFileAsync(upload.Profile, encrypted, output, Token));
                Assert.AreEqual("existing", await File.ReadAllTextAsync(output, Token));
                Assert.IsEmpty(directory.GetFiles("*.partial"));
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
