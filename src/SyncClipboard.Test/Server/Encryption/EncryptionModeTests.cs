using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.Server.Authentication;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace SyncClipboard.Test.Server.Encryption;

[TestClass]
public sealed class EncryptionModeTests
{
    private readonly AuthenticationTestHost _host = new();
    private const string Clipboard = "SyncClipboard.json";
    private const string Settings = "api/account/encryption";
    private const string Reset = Settings + "/reset";
    private const string Salt = "AAECAwQFBgcICQoLDA0ODw==";
    private const string Check = "api/encryption/check";
    private const string OwnerId = "default_user";
    private static readonly string Hash = new('A', 64);
    private static readonly string ProfileId = Profile.GetProfileId(ProfileType.Group, Hash);
    private static readonly object GroupId = new { type = "Group", hash = Hash };
    private static readonly string DataUrl = $"api/history/{ProfileId}/data";
    private static string ValidCheck() => "sc1." + Convert.ToBase64String(RandomNumberGenerator.GetBytes(55));
    private static string Ciphertext() => "sc1." + Convert.ToBase64String(RandomNumberGenerator.GetBytes(600));
    private string UserDirectory => Path.Combine(_host.Root, "server", "users", OwnerId);

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestInitialize]
    public void Setup()
    {
        _host.Open("user", "pass");
        using var db = _host.OpenDatabase();
        db.Users.Single().PasswordChangeRequired = false;
        db.Users.Add(new UserEntity
        {
            UserId = "other",
            UserName = "member",
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword("member", "pass"),
            PasswordChangeRequired = false
        });
        db.SaveChanges();
    }

    [TestCleanup]
    public void Cleanup() => _host.Dispose();

    private static HttpClient Client(WebApplication app, string name = "user")
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var credential = System.Text.Encoding.UTF8.GetBytes(name + ":pass");
        client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(credential));
        return client;
    }

    private async Task<HttpClient> BrowserAsync(WebApplication app)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await client.PostAsJsonAsync("api/session", new { userName = "user", password = "pass" }, Token);
        login.EnsureSuccessStatusCode();
        return client;
    }

    private async Task<EncryptionMode> ModeAsync(HttpClient client)
    {
        var caps = await client.GetFromJsonAsync<ServerCapabilitiesDto>("api/capabilities", Token);
        Assert.IsNotNull(caps?.Encryption);
        return caps.Encryption;
    }

    private Task<HttpResponseMessage> Switch(HttpClient web, bool enabled, string currentPassword = "pass") =>
        web.PostAsJsonAsync(Settings, new { enabled, currentPassword }, Token);

    private WebApplication Configure(bool embedded)
    {
        if (!embedded)
            return _host.Configure();

        var path = Path.Combine(_host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        return Web.ConfigureEmbedded(new ServerPara(0, _host.Root, false, "", "", true, path, false), _ => { });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SwitchRequiresFreshCredentialsAndPurgesOnlyTheCurrentAccountInBothDirections(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        using var other = Client(app, "member");
        Assert.AreEqual(new EncryptionMode(), await ModeAsync(client));
        using var premature = await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, premature.StatusCode);

        (await other.PutAsJsonAsync(Clipboard, new { text = "other" }, Token)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Clipboard, new { text = "original" }, Token)).EnsureSuccessStatusCode();
        (await client.PutAsync("file/temporary", new StringContent("old"), Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Switch(web, true, currentPassword: "wrong")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Switch(web, false)).StatusCode);
        Assert.AreEqual("original", (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        Assert.IsTrue(Directory.Exists(Path.Combine(UserDirectory, "uploads")));

        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = client.DefaultRequestHeaders.Authorization!.ToString()).Build();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = hub.On(nameof(ISyncClipboardClient.EncryptionChanged), () => { changed.TrySetResult(); });
        await hub.StartAsync(Token);

        (await Switch(web, true)).EnsureSuccessStatusCode();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = await web.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.IsTrue(settings.GetProperty("awaitingInitialization").GetBoolean());
        var enabled = await ModeAsync(client);
        Assert.IsTrue(enabled.Enabled);
        Assert.IsNull(enabled.Check);
        Assert.IsFalse(Directory.Exists(Path.Combine(UserDirectory, "uploads")));
        Assert.AreEqual("other", (await other.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        using var db = _host.OpenDatabase();
        Assert.IsFalse(db.HistoryRecords.Any(r => r.UserId == OwnerId));
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.GetAsync(Clipboard, Token)).StatusCode);
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, Salt);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.GetAsync(Clipboard, Token)).StatusCode);
        using var wrongSize = await client.PutAsJsonAsync(Check, new { check = Ciphertext(), salt = Salt }, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, wrongSize.StatusCode);
        using var invalid = await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = "short" }, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        var checks = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token)));
        Assert.AreEqual(1, checks.Count(r => r.IsSuccessStatusCode));
        Assert.AreEqual(1, checks.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        var winner = await checks.Single(r => r.IsSuccessStatusCode).Content.ReadFromJsonAsync<EncryptionMode>(Token);
        Assert.AreEqual(winner, await ModeAsync(client));
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        settings = await web.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.IsFalse(settings.GetProperty("awaitingInitialization").GetBoolean());
        using var plainClient = Client(app);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await plainClient.GetAsync(Clipboard, Token)).StatusCode);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed,
            (await plainClient.PutAsJsonAsync(Clipboard, new { text = "plain" }, Token)).StatusCode);
        Assert.AreEqual("", (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Clipboard, new { text = "plain" }, Token)).StatusCode);
        (await Upload(client, Ciphertext(), Ciphertext())).EnsureSuccessStatusCode();
        Assert.IsTrue(Directory.Exists(Path.Combine(UserDirectory, "history")));

        Assert.AreEqual(HttpStatusCode.Conflict, (await Switch(web, true)).StatusCode);
        CollectionAssert.AreEqual(Data, await client.GetByteArrayAsync(DataUrl, Token));
        (await Switch(web, false)).EnsureSuccessStatusCode();
        var disabled = await ModeAsync(client);
        Assert.IsFalse(disabled.Enabled);
        Assert.IsNull(disabled.Check);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.GetAsync(DataUrl, Token)).StatusCode);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await Upload(client, Ciphertext(), Ciphertext())).StatusCode);
        Assert.IsFalse(db.HistoryRecords.Any(r => r.UserId == OwnerId));
        Assert.IsFalse(Directory.Exists(Path.Combine(UserDirectory, "history")));
        Assert.AreEqual(0L, db.UserStorageQuotas.Single(q => q.UserId == OwnerId).UsedBytes);
        client.DefaultRequestHeaders.Remove(EncryptionMode.EncryptedHeader);
        (await client.PutAsJsonAsync(Clipboard, new { text = "plain" }, Token)).EnsureSuccessStatusCode();
    }

    [TestMethod]
    public async Task SignalRUsesTheActiveModeForClipboardAndHistoryEvents()
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = client.DefaultRequestHeaders.Authorization!.ToString()).Build();
        var changes = Channel.CreateUnbounded<string>();
        hub.On<ProfileDto>(nameof(ISyncClipboardClient.RemoteProfileChanged), _ => changes.Writer.TryWrite("plain profile"));
        hub.On<HistoryRecordDto>(nameof(ISyncClipboardClient.RemoteHistoryChanged), _ => changes.Writer.TryWrite("plain history"));
        hub.On<ProfileDto>(nameof(ISyncClipboardClient.EncryptedProfileChanged),
            dto => changes.Writer.TryWrite($"encrypted profile:{dto.Text}"));
        hub.On<HistoryRecordDto>(nameof(ISyncClipboardClient.EncryptedHistoryChanged),
            dto => changes.Writer.TryWrite($"encrypted history:{dto.Text}"));
        hub.On("BatchEnd", () => changes.Writer.TryWrite("end"));
        await hub.StartAsync(Token);

        async Task VerifyBatchAsync(params string[] expected)
        {
            var context = app.Services.GetRequiredService<IHubContext<SyncClipboardHub>>();
            await context.Clients.User(OwnerId).SendAsync("BatchEnd", Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            List<string> observed = [];
            while (await changes.Reader.ReadAsync(timeout.Token) is { } message && message != "end")
                observed.Add(message);
            CollectionAssert.AreEquivalent(expected, observed);
        }

        (await client.PutAsJsonAsync(Clipboard, new { text = "original" }, Token)).EnsureSuccessStatusCode();
        await VerifyBatchAsync("plain history", "plain profile");

        (await Switch(web, true)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, Salt);
        (await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token)).EnsureSuccessStatusCode();
        var text = Ciphertext();
        (await Upload(client, text, Ciphertext())).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).EnsureSuccessStatusCode();
        var history = $"encrypted history:{text}";
        await VerifyBatchAsync(history, history, $"encrypted profile:{text}");

        (await Switch(web, false)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Remove(EncryptionMode.EncryptedHeader);
        (await client.PutAsJsonAsync(Clipboard, new { text = "new" }, Token)).EnsureSuccessStatusCode();
        await VerifyBatchAsync("plain history", "plain profile");
    }

    [TestMethod]
    public async Task CanDisableEncryptionBeforeSetup()
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        (await Switch(web, true)).EnsureSuccessStatusCode();
        Assert.AreEqual(new EncryptionMode(true), await ModeAsync(client));
        (await Switch(web, false)).EnsureSuccessStatusCode();
        Assert.AreEqual(new EncryptionMode(), await ModeAsync(client));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisableAfterSetupOrResetClearsOnlyTheCurrentAccount(bool reset)
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        using var other = Client(app, "member");
        (await other.PutAsJsonAsync(Clipboard, new { text = "other" }, Token)).EnsureSuccessStatusCode();
        (await Switch(web, true)).EnsureSuccessStatusCode();
        if (reset)
        {
            (await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token)).EnsureSuccessStatusCode();
            (await web.PostAsJsonAsync(Reset, new { currentPassword = "pass" }, Token)).EnsureSuccessStatusCode();
        }

        var salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        (await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt }, Token)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, salt);
        var text = Ciphertext();
        (await Upload(client, text, Ciphertext())).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).EnsureSuccessStatusCode();

        Assert.AreEqual(text, (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        var record = await client.GetFromJsonAsync<HistoryRecordDto>($"api/history/{ProfileId}", Token);
        Assert.AreEqual(text, record?.Text);
        CollectionAssert.AreEqual(Data, await client.GetByteArrayAsync(DataUrl, Token));
        (await Switch(web, false)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Remove(EncryptionMode.EncryptedHeader);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(DataUrl, Token)).StatusCode);
        Assert.AreEqual("other", (await other.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
    }

    [TestMethod]
    public async Task SwitchDrainsOldRequestsAndLeavesOtherAccountsAvailable()
    {
        await using var app = _host.Configure();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Use(async (http, next) =>
        {
            if (http.Request.Path == "/file/pending")
            {
                paused.TrySetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            }
            else if (http.Request.Method == "POST" && http.Request.Path == "/" + Settings)
            {
                switching.TrySetResult();
            }
            await next(http);
        });
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        using var other = Client(app, "member");
        var upload = client.PutAsync("file/pending", new StringContent("old"), Token);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var change = Switch(web, true);
        try
        {
            await switching.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            (await other.PutAsJsonAsync(Clipboard, new { text = "other" }, Token)).EnsureSuccessStatusCode();
            Assert.IsFalse(change.IsCompleted);
        }
        finally
        {
            resume.TrySetResult();
        }
        (await upload).EnsureSuccessStatusCode();
        (await change).EnsureSuccessStatusCode();
        Assert.IsFalse(Directory.Exists(Path.Combine(UserDirectory, "uploads")));
        Assert.AreEqual(HttpStatusCode.PreconditionFailed,
            (await client.PutAsync("file/pending", new StringContent("obsolete"), Token)).StatusCode);
    }

    private static readonly byte[] Data = "opaque attachment"u8.ToArray();

    private async Task<HttpResponseMessage> Upload(
        HttpClient client, string text, string title, string? digest = null, byte[]? data = null)
    {
        data ??= Data;
        using var body = new MultipartFormDataContent
        {
            { new StringContent("Group"), "type" },
            { new StringContent(Hash), "hash" },
            { new StringContent(text), "text" },
            { new StringContent(title), "title" },
            { new StringContent(JsonSerializer.Serialize(new[] { title })), "tags" },
            { new StringContent("true"), "hasData" },
            { new ByteArrayContent(data), "data", "ignored.zip" }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/history") { Content = body };
        request.Headers.Add("X-SyncClipboard-Transfer-Data-Hash", digest ?? Convert.ToHexString(SHA256.HashData(data)));
        return await client.SendAsync(request, Token);
    }

    [TestMethod]
    public async Task EncryptedGroupIsOpaqueVerifiedDeduplicatedAndReusableAsCurrent()
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        (await Switch(web, true)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, Salt);
        (await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token)).EnsureSuccessStatusCode();

        var text = Ciphertext();
        var title = Ciphertext();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Upload(client, text, "plain")).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Upload(client, text, title, Hash)).StatusCode);
        (await Upload(client, text, title)).EnsureSuccessStatusCode();
        var duplicate = await Upload(client, Ciphertext(), title);
        var stored = await duplicate.Content.ReadFromJsonAsync<HistoryRecordDto>(Token);
        Assert.IsNotNull(stored);
        Assert.AreEqual(text, stored.Text);
        Assert.AreEqual(title, stored.Title);
        Assert.AreEqual(title, stored.Tags?.Single());
        Assert.IsTrue(stored.HasData);
        (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).EnsureSuccessStatusCode();
        var profile = await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token);
        Assert.IsNotNull(profile);
        Assert.AreEqual(text, profile.Text);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(Data)), profile.TransferDataHash);
        CollectionAssert.AreEqual(Data, await client.GetByteArrayAsync(DataUrl, Token));
        using var db = _host.OpenDatabase();
        var entity = db.HistoryRecords.Single(r => r.UserId == OwnerId);
        Assert.IsEmpty(entity.FilePaths);
        Assert.AreEqual(Hash + ".sc", entity.TransferDataFile);
        var path = $"api/history/Group/{Hash}";
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync(path, new { title = "plain" }, Token)).StatusCode);
        var updated = Ciphertext();
        (await client.PatchAsJsonAsync(path, new { title = updated, tags = new[] { updated } }, Token)).EnsureSuccessStatusCode();
        var record = await client.GetFromJsonAsync<HistoryRecordDto>($"api/history/{ProfileId}", Token);
        Assert.IsNotNull(record);
        Assert.AreEqual(updated, record.Title);
        Assert.AreEqual(updated, record.Tags?.Single());
    }

    [TestMethod]
    public async Task ConcurrentUploadsPublishOneMatchingPairAndOnlyRestoreWithVerifiedData()
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        (await Switch(web, true)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, Salt);

        var first = Ciphertext();
        var second = Ciphertext();
        var otherData = RandomNumberGenerator.GetBytes(90);
        var replies = await Task.WhenAll(Upload(client, first, Ciphertext()), Upload(client, second, Ciphertext(), data: otherData));
        foreach (var reply in replies)
            reply.EnsureSuccessStatusCode();
        var winner = (await replies[0].Content.ReadFromJsonAsync<HistoryRecordDto>(Token))!.Text;
        Assert.AreEqual(winner, (await replies[1].Content.ReadFromJsonAsync<HistoryRecordDto>(Token))?.Text);
        var expected = winner == first ? Data : otherData;
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Upload(client, Ciphertext(), Ciphertext(), Hash)).StatusCode);
        (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).EnsureSuccessStatusCode();
        var current = await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token);
        Assert.AreEqual(winner, current?.Text);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(expected)), current?.TransferDataHash);
        CollectionAssert.AreEqual(expected, await client.GetByteArrayAsync(DataUrl, Token));

        var path = $"api/history/Group/{Hash}";
        (await client.PatchAsJsonAsync(path, new { isDelete = true }, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).StatusCode);
        Assert.AreEqual("", (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Upload(client, Ciphertext(), Ciphertext(), Hash)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(DataUrl, Token)).StatusCode);

        var replacement = Ciphertext();
        var newData = RandomNumberGenerator.GetBytes(75);
        (await Upload(client, replacement, Ciphertext(), data: newData)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(replacement, (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        CollectionAssert.AreEqual(newData, await client.GetByteArrayAsync(DataUrl, Token));
    }

    [TestMethod]
    public async Task ResetRequiresWebSessionLoginPasswordAndInitializedAccount()
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        var request = new { currentPassword = "pass" };
        Assert.AreEqual(HttpStatusCode.Conflict, (await web.PostAsJsonAsync(Reset, request, Token)).StatusCode);
        (await Switch(web, true)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Conflict, (await web.PostAsJsonAsync(Reset, request, Token)).StatusCode);
        var check = ValidCheck();
        (await client.PutAsJsonAsync(Check, new { check, salt = Salt }, Token)).EnsureSuccessStatusCode();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Reset, request, Token)).StatusCode);
        using var wrong = await web.PostAsJsonAsync(Reset, request with { currentPassword = "wrong" }, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, wrong.StatusCode);
        var error = await wrong.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.AreEqual("incorrect_current_password", error.GetProperty("code").GetString());
        web.DefaultRequestHeaders.Remove("X-SyncClipboard-Request");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await web.PostAsJsonAsync(Reset, request, Token)).StatusCode);
        Assert.AreEqual(new EncryptionMode(true, check, Salt: Salt), await ModeAsync(client));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResetClearsOnlyCurrentAccountAndRejectsStaleDevicesAndConcurrentResets(bool embedded)
    {
        await using var app = Configure(embedded);
        await app.StartAsync(Token);
        using var web = await BrowserAsync(app);
        using var client = Client(app);
        using var other = Client(app, "member");
        (await other.PutAsJsonAsync(Clipboard, new { text = "other" }, Token)).EnsureSuccessStatusCode();
        (await Switch(web, true)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, Salt);
        (await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token)).EnsureSuccessStatusCode();
        var text = Ciphertext();
        (await Upload(client, text, Ciphertext())).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).EnsureSuccessStatusCode();

        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = client.DefaultRequestHeaders.Authorization!.ToString()).Build();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = hub.On(nameof(ISyncClipboardClient.EncryptionChanged), () => { changed.TrySetResult(); });
        await hub.StartAsync(Token);
        var request = new { currentPassword = "pass" };
        var replies = await Task.WhenAll(web.PostAsJsonAsync(Reset, request, Token), web.PostAsJsonAsync(Reset, request, Token));
        using var success = replies.Single(r => r.StatusCode == HttpStatusCode.OK);
        using var conflict = replies.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        var error = await conflict.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.AreEqual("encryption_changed", error.GetProperty("code").GetString());
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var result = await success.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.IsTrue(result.GetProperty("enabled").GetBoolean());
        Assert.IsTrue(result.GetProperty("awaitingInitialization").GetBoolean());
        Assert.AreEqual(new EncryptionMode(true), await ModeAsync(client));
        Assert.AreEqual("other", (await other.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        using var db = _host.OpenDatabase();
        Assert.IsFalse(db.HistoryRecords.Any(r => r.UserId == OwnerId));
        Assert.IsFalse(Directory.Exists(Path.Combine(UserDirectory, "history")));
        Assert.AreEqual(0L, db.UserStorageQuotas.Single(q => q.UserId == OwnerId).UsedBytes);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.GetAsync(Clipboard, Token)).StatusCode);

        var salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        (await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt }, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await Upload(client, text, Ciphertext())).StatusCode);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.PutAsJsonAsync(Clipboard, GroupId, Token)).StatusCode);
        client.DefaultRequestHeaders.Remove(EncryptionMode.EncryptedHeader);
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, salt);
        Assert.AreEqual("", (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        (await Upload(client, Ciphertext(), Ciphertext())).EnsureSuccessStatusCode();
        CollectionAssert.AreEqual(Data, await client.GetByteArrayAsync(DataUrl, Token));
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("null")]
    [DataRow("""{}""")]
    [DataRow("""{"Enabled":true,"Salt":"AAECAwQFBgcICQoLDA0ODw=="}""")]
    [DataRow("""{"Enabled":false,"Version":2}""")]
    [DataRow("""{"Enabled":false,"Salt":"AAECAwQFBgcICQoLDA0ODw=="}""")]
    [DataRow("""{"Enabled":true,"Check":"invalid","Salt":"short"}""")]
    [DataRow("""{"Enabled":false,"Check":"invalid","Salt":"AAECAwQFBgcICQoLDA0ODw=="}""")]
    public async Task CorruptSettingsBlockSyncForOnlyTheAffectedAccount(string json)
    {
        Directory.CreateDirectory(UserDirectory);
        var original = await new TextProfile("original").ToProfileDto(Token);
        await File.WriteAllTextAsync(Path.Combine(UserDirectory, Clipboard), JsonSerializer.Serialize(original), Token);
        var path = Path.Combine(UserDirectory, "encryption.json");
        await File.WriteAllTextAsync(path, json, Token);

        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var client = Client(app);
        using var other = Client(app, "member");
        Assert.IsFalse((await client.GetAsync("api/capabilities", Token)).IsSuccessStatusCode);
        Assert.IsFalse((await client.PutAsJsonAsync(Clipboard, new { text = "replacement" }, Token)).IsSuccessStatusCode);
        (await other.PutAsJsonAsync(Clipboard, new { text = "other" }, Token)).EnsureSuccessStatusCode();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new EncryptionMode()), Token);
        Assert.AreEqual("original", (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
    }

    [TestMethod]
    [DataRow("invalid")]
    [DataRow("")]
    public async Task DamagedCheckIsVisibleToClientsAndResettableOnlyThroughWebSettings(string check)
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var client = Client(app);
        using var web = await BrowserAsync(app);
        (await Switch(web, true)).EnsureSuccessStatusCode();
        using var invalid = await client.PutAsJsonAsync(Check, new { check, salt = Salt }, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);

        var damaged = new EncryptionMode(true, check, Salt: Salt);
        var path = Path.Combine(UserDirectory, "encryption.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(damaged), Token);
        Assert.AreEqual(damaged, await ModeAsync(client));
        var settings = await web.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.AreEqual("invalid", settings.GetProperty("issue").GetString());
        client.DefaultRequestHeaders.Add(EncryptionMode.EncryptedHeader, Salt);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.GetAsync(Clipboard, Token)).StatusCode);
        using var replace = await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, replace.StatusCode);

        (await web.PostAsJsonAsync(Reset, new { currentPassword = "pass" }, Token)).EnsureSuccessStatusCode();
        Assert.AreEqual(new EncryptionMode(true), await ModeAsync(client));
    }

    [TestMethod]
    [DataRow("bad json", "invalid", true)]
    [DataRow("""{"Enabled":false,"Version":2}""", "invalid", true)]
    [DataRow("""{"Enabled":true,"Check":"bad","Salt":"bad"}""", "invalid", true)]
    [DataRow("""{"Enabled":false,"Pending":true}""", "pending", false)]
    [DataRow("""{"Enabled":true,"Pending":true}""", "pending", true)]
    public async Task WebResetRecoversInterruptedOrInvalidSettingsAfterConfirmation(
        string json, string issue, bool expectedEnabled)
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var client = Client(app);
        using var other = Client(app, "member");
        using var web = await BrowserAsync(app);
        (await client.PutAsJsonAsync(Clipboard, new { text = "original" }, Token)).EnsureSuccessStatusCode();
        (await other.PutAsJsonAsync(Clipboard, new { text = "other" }, Token)).EnsureSuccessStatusCode();
        var path = Path.Combine(UserDirectory, "encryption.json");
        await File.WriteAllTextAsync(path, json, Token);

        var settings = await web.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.AreEqual(issue, settings.GetProperty("issue").GetString());
        Assert.AreEqual(expectedEnabled, settings.GetProperty("enabled").GetBoolean());
        Assert.IsFalse(settings.GetProperty("awaitingInitialization").GetBoolean());
        Assert.IsFalse(settings.TryGetProperty("check", out _));
        Assert.IsFalse(settings.TryGetProperty("salt", out _));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Switch(web, !expectedEnabled)).StatusCode);
        using var wrong = await web.PostAsJsonAsync(Reset, new { currentPassword = "wrong" }, Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.AreEqual(json, await File.ReadAllTextAsync(path, Token));
        using (var db = _host.OpenDatabase())
            Assert.IsTrue(db.HistoryRecords.Any(r => r.UserId == OwnerId));

        using var reset = await web.PostAsJsonAsync(Reset, new { currentPassword = "pass" }, Token);
        reset.EnsureSuccessStatusCode();
        var result = await reset.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.AreEqual(JsonValueKind.Null, result.GetProperty("issue").ValueKind);
        Assert.AreEqual(expectedEnabled, result.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(expectedEnabled, result.GetProperty("awaitingInitialization").GetBoolean());
        Assert.AreEqual(new EncryptionMode(expectedEnabled), await ModeAsync(client));
        Assert.AreEqual("other", (await other.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
        using var clean = _host.OpenDatabase();
        Assert.IsFalse(clean.HistoryRecords.Any(r => r.UserId == OwnerId));
        if (expectedEnabled)
            Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.GetAsync(Clipboard, Token)).StatusCode);
        else
            Assert.AreEqual(string.Empty, (await client.GetFromJsonAsync<ProfileDto>(Clipboard, Token))?.Text);
    }

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    [TestCategory("PlatformLinux")]
    public async Task InaccessibleAccountDirectoryCannotExposeCachedClipboardAsPlaintext()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Unix directory permissions.");
            return;
        }

        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var client = Client(app);
        (await client.PutAsJsonAsync(Clipboard, new { text = "original" }, Token)).EnsureSuccessStatusCode();
        var path = Path.Combine(UserDirectory, "encryption.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new EncryptionMode(true)), Token);
        using var web = await BrowserAsync(app);
        var permissions = File.GetUnixFileMode(UserDirectory);
        try
        {
            File.SetUnixFileMode(UserDirectory, UnixFileMode.None);
            if (File.Exists(path))
                Assert.Inconclusive("Current process can bypass directory permissions.");
            Assert.IsFalse((await client.GetAsync("api/capabilities", Token)).IsSuccessStatusCode);
            Assert.IsFalse((await client.GetAsync(Clipboard, Token)).IsSuccessStatusCode);
            Assert.IsFalse((await web.GetAsync(Settings, Token)).IsSuccessStatusCode);
            Assert.IsFalse((await web.PostAsJsonAsync(Reset, new { currentPassword = "pass" }, Token)).IsSuccessStatusCode);
        }
        finally
        {
            File.SetUnixFileMode(UserDirectory, permissions);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartupFinishesAllInterruptedSwitchesBeforeAnyRequests(bool embedded)
    {
        await using (var app = Configure(embedded))
        {
            await app.StartAsync(Token);
            using var client = Client(app);
            using var member = Client(app, "member");
            (await client.PutAsJsonAsync(Clipboard, new { text = "original" }, Token)).EnsureSuccessStatusCode();
            (await client.PutAsync("file/temporary", new StringContent("old"), Token)).EnsureSuccessStatusCode();
            (await member.PutAsJsonAsync(Clipboard, new { text = "other" }, Token)).EnsureSuccessStatusCode();
        }
        using (var db = _host.OpenDatabase())
        {
            db.Users.Single(u => u.UserId == "other").State = UserState.Disabled;
            await db.SaveChangesAsync(Token);
        }
        var pending = new EncryptionMode(true, Pending: true);
        var initialized = new EncryptionMode(true, ValidCheck(), Pending: true, Salt: Salt);
        var path = Path.Combine(UserDirectory, "encryption.json");
        var otherPath = Path.Combine(_host.Root, "server", "users", "other", "encryption.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(pending), Token);
        await File.WriteAllTextAsync(otherPath, JsonSerializer.Serialize(initialized), Token);
        await using var restarted = Configure(embedded);
        await restarted.StartAsync(Token);

        var owner = JsonSerializer.Deserialize<EncryptionMode>(await File.ReadAllTextAsync(path, Token));
        var other = JsonSerializer.Deserialize<EncryptionMode>(await File.ReadAllTextAsync(otherPath, Token));
        Assert.AreEqual(pending with { Pending = false }, owner);
        Assert.AreEqual(initialized with { Pending = false }, other);
        Assert.IsFalse(Directory.Exists(Path.Combine(UserDirectory, "uploads")));
        using var reopened = _host.OpenDatabase();
        Assert.IsFalse(reopened.HistoryRecords.Any());
        Assert.IsTrue(reopened.UserStorageQuotas.All(q => q.UsedBytes == 0));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProbingPendingAccountLeavesDataUntouchedAndSyncBlocked(bool enabled)
    {
        await using var app = _host.Configure();
        await app.StartAsync(Token);
        using var client = Client(app);
        using var web = await BrowserAsync(app);
        (await client.PutAsJsonAsync(Clipboard, new { text = "original" }, Token)).EnsureSuccessStatusCode();
        var pending = new EncryptionMode(enabled, Pending: true);
        var path = Path.Combine(UserDirectory, "encryption.json");
        var json = JsonSerializer.Serialize(pending);
        await File.WriteAllTextAsync(path, json, Token);

        await using var hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + SignalRConstants.HubPath,
            options => options.Headers["Authorization"] = client.DefaultRequestHeaders.Authorization!.ToString()).Build();
        var firstEvent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On(nameof(ISyncClipboardClient.EncryptionChanged), () => firstEvent.TrySetResult("changed"));
        hub.On("ProbeComplete", () => firstEvent.TrySetResult("complete"));
        await hub.StartAsync(Token);
        Assert.AreEqual(pending, await ModeAsync(client));
        var settings = await web.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.AreEqual("pending", settings.GetProperty("issue").GetString());
        Assert.AreEqual(enabled, settings.GetProperty("enabled").GetBoolean());
        Assert.IsFalse(settings.GetProperty("awaitingInitialization").GetBoolean());
        var context = app.Services.GetRequiredService<IHubContext<SyncClipboardHub>>();
        await context.Clients.User(OwnerId).SendAsync("ProbeComplete", Token);
        Assert.AreEqual("complete", await firstEvent.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));

        Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await client.GetAsync(Clipboard, Token)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Switch(web, !enabled)).StatusCode);
        using var initialize = await client.PutAsJsonAsync(Check, new { check = ValidCheck(), salt = Salt }, Token);
        Assert.AreEqual(HttpStatusCode.Conflict, initialize.StatusCode);
        Assert.AreEqual(json, await File.ReadAllTextAsync(path, Token));
        var clipboard = await File.ReadAllTextAsync(Path.Combine(UserDirectory, Clipboard), Token);
        Assert.AreEqual("original", JsonSerializer.Deserialize<ProfileDto>(clipboard)?.Text);
        using var db = _host.OpenDatabase();
        Assert.IsTrue(db.HistoryRecords.Any(r => r.UserId == OwnerId));
    }
}
