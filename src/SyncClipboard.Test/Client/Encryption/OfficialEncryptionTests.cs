using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Client.History;
using SyncClipboard.Test.Server.Authentication;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace SyncClipboard.Test.Client.Encryption;

[TestClass]
public sealed class OfficialEncryptionTests
{
    private const string Password = "独立的加密密码-2026";
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    public async Task TwoDesktops_Current_History_Dedup_Edit_File_Reset_Disable()
    {
        using var host = new AuthenticationTestHost();
        host.Open("owner", "login");
        using (var db = host.OpenDatabase())
        {
            db.Users.Single().PasswordChangeRequired = false;
            await db.SaveChangesAsync(Token);
        }
        await using var app = host.Configure();
        var historyReads = 0;
        JsonElement publication = default;
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (HttpMethods.IsGet(request.Method) && request.Path.StartsWithSegments("/api/history"))
                Interlocked.Increment(ref historyReads);
            if (HttpMethods.IsPut(request.Method) && request.Path == "/SyncClipboard.json")
            {
                request.EnableBuffering();
                publication = await request.ReadFromJsonAsync<JsonElement>(Token);
                request.Body.Position = 0;
            }
            await next(context);
        });
        await app.StartAsync(Token);
        var address = new Uri(app.Urls.Single());
        using var browser = new HttpClient { BaseAddress = address };
        browser.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await browser.PostAsJsonAsync("api/session", new { userName = "owner", password = "login" }, Token);
        login.EnsureSuccessStatusCode();

        using var enabled = await browser.PostAsJsonAsync("api/account/encryption",
            new { enabled = true, currentPassword = "login" }, Token);
        enabled.EnsureSuccessStatusCode();

        using var plain = new Device(address, encryptionEnabled: false);
        await AssertModeMismatchAsync(plain);

        using var alice = new Device(address, encryptionEnabled: true);
        await alice.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Setup, alice.Manager.Status);
        await alice.Encryption.UnlockAsync(Password, false);
        using var bob = new Device(address, encryptionEnabled: true);
        await bob.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Locked, bob.Manager.Status);
        await Assert.ThrowsExactlyAsync<CryptographicException>(() => bob.Encryption.UnlockAsync("wrong password", false));
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => bob.Server.GetHistoryAsync(token: Token));
        await bob.Encryption.UnlockAsync(Password, false);

        const string text = "Confidential clipboard text";
        var profile = new TextProfile(text);
        await alice.Server.SetProfileAsync(profile, cancellationToken: Token);
        await AssertModeMismatchAsync(plain);
        var current = await bob.Server.GetProfileAsync(Token);
        Assert.AreEqual(text, current.DisplayText);
        await bob.Server.SetProfileAsync(current, cancellationToken: Token);
        Assert.AreEqual(2, historyReads, "Each publication needs only the queue's deduplication lookup.");
        Assert.HasCount(2, publication.EnumerateObject().ToArray());
        Assert.AreEqual(nameof(ProfileType.Text), publication.GetProperty("type").GetString());
        var record = (await bob.Server.GetHistoryAsync(token: Token)).Single();
        Assert.AreEqual(await profile.GetHash(Token), record.Hash);
        await bob.Server.UpdateHistoryAsync(record.Type, record.Hash, new HistoryRecordUpdateDto
        {
            Title = "Confidential title",
            Tags = ["Confidential tag", "Confidential tag"],
            Version = record.Version + 1
        }, Token);
        var updated = (await alice.Server.GetHistoryAsync(searchText: "Confidential", token: Token)).Single();
        Assert.AreEqual("Confidential title", updated.Title);
        Assert.AreEqual("Confidential tag", updated.Tags!.Single());
        var raw = (await alice.Adapter.GetHistoryAsync(token: Token)).Single();
        Assert.AreEqual(raw.Hash, publication.GetProperty("hash").GetString());
        Assert.AreNotEqual(record.Hash, raw.Hash);
        Assert.DoesNotContain("Confidential", JsonSerializer.Serialize(raw));
        Assert.DoesNotContain(Password, File.ReadAllText(alice.Config.Path));

        var path = Path.Combine(alice.GetPersistentDir(), "Confidential.bin");
        var bytes = RandomNumberGenerator.GetBytes(192000);
        await File.WriteAllBytesAsync(path, bytes, Token);
        await alice.Server.SetProfileAsync(new FileProfile(path), cancellationToken: Token);
        var encrypted = await alice.Adapter.GetCurrentProfileAsync(Token);
        Assert.DoesNotContain("Confidential", JsonSerializer.Serialize(encrypted));
        var downloaded = (FileProfile)await bob.Server.GetProfileAsync(Token);
        Assert.AreEqual("Confidential.bin", downloaded.FileName);
        await bob.Server.DownloadProfileDataAsync(downloaded, cancellationToken: Token);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(downloaded.FullPath!, Token));

        var directory = Directory.CreateDirectory(Path.Combine(alice.GetPersistentDir(), "Confidential-folder"));
        var image = Path.Combine(directory.FullName, "测试.png");
        await File.WriteAllBytesAsync(image, bytes, Token);
        Profile[] profiles = [new TextProfile(new string('文', 20000)), new ImageProfile(image), new GroupProfile([path, directory.FullName])];
        foreach (var local in profiles)
        {
            await alice.Server.SetProfileAsync(local, cancellationToken: Token);
            var remote = await bob.Server.GetProfileAsync(Token);
            Assert.AreEqual(local.Type, remote.Type);
            Assert.AreEqual(await local.GetHash(Token), await remote.GetHash(Token));
            await bob.Server.DownloadProfileDataAsync(remote, cancellationToken: Token);
            Assert.IsTrue(await remote.IsDataComplete(true, Token));
        }

        Assert.IsEmpty(await bob.Server.GetHistoryAsync(searchText: "Missing term", token: Token));
        Assert.AreEqual(record.Hash, (await bob.Server.GetHistoryAsync(searchText: "Confidential title", token: Token)).Single().Hash);
        var salt = alice.Encryption.State.Mode!.Salt;
        using var reset = await browser.PostAsJsonAsync("api/account/encryption/reset", new { currentPassword = "login" }, Token);
        reset.EnsureSuccessStatusCode();
        await alice.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Setup, alice.Manager.Status);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => alice.Server.GetHistoryAsync(token: Token));

        const string replacementPassword = "replacement secret";
        using var fresh = new Device(address, encryptionEnabled: true);
        await fresh.Encryption.RefreshAsync();
        await fresh.Encryption.UnlockAsync(replacementPassword, false);
        Assert.AreNotEqual(salt, fresh.Encryption.State.Mode!.Salt);
        Assert.IsEmpty(await fresh.Server.GetHistoryAsync(token: Token));
        var stale = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => bob.Adapter.GetCurrentProfileAsync(Token));
        Assert.AreEqual(System.Net.HttpStatusCode.PreconditionFailed, stale.StatusCode);
        await bob.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.Locked, bob.Manager.Status);
        await Assert.ThrowsExactlyAsync<CryptographicException>(() => bob.Encryption.UnlockAsync(Password, false));
        await bob.Encryption.UnlockAsync(replacementPassword, false);
        Assert.AreEqual(EncryptionStatus.Unlocked, bob.Manager.Status);
        await bob.Server.SetProfileAsync(new TextProfile("after reset"), cancellationToken: Token);
        Assert.AreEqual("after reset", (await fresh.Server.GetProfileAsync(Token)).DisplayText);

        using var disabled = await browser.PostAsJsonAsync("api/account/encryption",
            new { enabled = false, currentPassword = "login" }, Token);
        disabled.EnsureSuccessStatusCode();
        var rejected = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => fresh.Server.GetHistoryAsync(token: Token));
        Assert.AreEqual(System.Net.HttpStatusCode.PreconditionFailed, rejected.StatusCode);
        await AssertModeMismatchAsync(fresh);

        await plain.Encryption.RefreshAsync();
        Assert.IsEmpty(await plain.Server.GetHistoryAsync(token: Token));
        await plain.Server.SetProfileAsync(profile, cancellationToken: Token);
        Assert.AreEqual(text, (await plain.Adapter.GetCurrentProfileAsync(Token))?.Text);
        Assert.AreEqual(text, (await plain.Server.GetHistoryAsync(token: Token)).Single().Text);
    }

    private async Task AssertModeMismatchAsync(Device device)
    {
        await device.Encryption.RefreshAsync();
        Assert.AreEqual(EncryptionStatus.ModeMismatch, device.Manager.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.Encryption.UnlockAsync(Password, false));

        var profile = new TextProfile("do not publish");
        var blocked = await Assert.ThrowsExactlyAsync<RemoteServerException>(() => device.Server.GetProfileAsync(Token));
        Assert.IsInstanceOfType<EncryptionSyncException>(blocked.InnerException);
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() =>
            device.Server.SetProfileAsync(profile, cancellationToken: Token));

        var record = new HistoryRecordDto
        {
            Type = profile.Type,
            Hash = await profile.GetHash(Token),
            Text = profile.DisplayText
        };
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() => device.Server.GetHistoryAsync(token: Token));
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() =>
            device.Server.UploadHistoryAsync(record, null, cancellationToken: Token));
        await Assert.ThrowsExactlyAsync<EncryptionSyncException>(() =>
            device.Server.UpdateHistoryAsync(record.Type, record.Hash, new() { Title = "do not publish" }, Token));
    }

    private sealed class Device : IProfileEnv, IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
        private readonly HistoryDbContext _db = new();
        private readonly ServiceProvider _services;
        private readonly HistoryTransferQueue _queue;
        private readonly SemaphoreSlim _gate = new(1, 1);
        public OfficialAdapter Adapter { get; }
        public OfficialEventDrivenServer Server { get; }
        public EncryptionManager Manager { get; }
        public ServerEncryption Encryption => ((IRemoteClipboardServer)Server).Encryption!;
        public ConfigManager Config { get; }

        public Device(Uri address, bool encryptionEnabled)
        {
            Config = new ConfigManager(Path.Combine(_dir.FullName, "config.json"), new([]));
            var logger = Mock.Of<ILogger>();
            Adapter = new OfficialAdapter(logger, Mock.Of<IAppConfig>());
            Adapter.SetConfig(new OfficialConfig
            {
                UserName = "owner",
                Password = "login",
                RemoteURL = address.AbsoluteUri,
                RequireEndToEndEncryption = encryptionEnabled
            }, new());
            Adapter.ReCreateHttpClient();
            Manager = new EncryptionManager(Config);

            // As in HistoryUploadCoordinationTests, keep the application DB, services and global config out of the test.
            _db.Database.SetConnectionString("Data Source=:memory:");
            _db.Database.OpenConnection();
            _db.Database.Migrate();
            var history = (HistoryManager)RuntimeHelpers.GetUninitializedObject(typeof(HistoryManager));
            Set(history, "_dbContextFactory", HistoryTestDatabase.CreateFactory(_db));
            Set(history, "_dbSemaphore", _gate);
            Set(history, "_profileEnv", this);
            Set(history, "_logger", logger);
            Set(history, "_historyConfig", new HistoryConfig { MaxItemCount = 0 });
            Set(history, "_runtimeHistoryConfig", new RuntimeHistoryConfig());
            var factory = (RemoteClipboardServerFactory)RuntimeHelpers.GetUninitializedObject(typeof(RemoteClipboardServerFactory));
            Set(factory, "_serverStateLock", RuntimeHelpers.GetUninitializedObject(typeof(Lock)));
            _queue = new HistoryTransferQueue(logger, factory, history, this, Config, new ConfigBase());
            _services = new ServiceCollection().AddSingleton(logger).AddSingleton(Mock.Of<ITrayIcon>())
                .AddSingleton<IProfileEnv>(this).AddSingleton(Manager).AddSingleton(_queue).BuildServiceProvider();
            Server = new OfficialEventDrivenServer(_services, Adapter);
            Encryption.Activate(null);
            Set(factory, "_current", Server);
        }

        private static void Set(object target, string name, object value) =>
            target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);

        public string GetPersistentDir() => _dir.FullName;
        public string GetHistoryPersistentDir() => _dir.FullName;

        public void Dispose()
        {
            Server.Dispose();
            _queue.Dispose();
            _gate.Dispose();
            _services.Dispose();
            Manager.Dispose();
            _db.Dispose();
            _dir.Delete(true);
        }
    }
}
