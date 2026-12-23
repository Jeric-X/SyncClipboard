using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace SyncClipboard.Test.Server.Authentication;

internal sealed class PasswordRecoveryScenario(AuthenticationTestHost host, CancellationToken token)
{
    private const string Settings = "/api/account/history-settings";
    private const string Clipboard = "/SyncClipboard.json";
    private const string Attachment = "/file/saved.txt";

    private static AuthenticationHeaderValue Basic(string name, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{password}")));

    public async Task<string> PrepareAsync(string damage)
    {
        File.WriteAllText(host.LegacyPath, """
            {"AppSettings":{"UserName":"owner","Password":"original","MaxSavedHistoryCount":27,
                "HistoryRetentionMinutes":90,"ProtectTaggedRecords":false,"ProtectTitledRecords":true}}
            """);
        await using (var app = host.Configure())
        {
            await app.StartAsync(token);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Authorization = Basic("owner", "original");
            var path = Path.Combine(host.Root, "saved.txt");
            File.WriteAllText(path, "attachment");
            var profile = await new FileProfile(path).ToProfileDto(token);
            using var upload = await client.PutAsync(Attachment, new StringContent("attachment"), token);
            upload.EnsureSuccessStatusCode();
            using var saved = await client.PutAsJsonAsync(Clipboard, profile, token);
            saved.EnsureSuccessStatusCode();
            await app.StopAsync(token);
        }

        using var db = host.OpenDatabase();
        var owner = db.Users.Single();
        var hash = owner.PasswordHash;
        owner.PasswordHash = damage switch
        {
            "empty" => "",
            "invalid" => "bad hash!",
            "truncated" => hash[..8],
            "altered" => hash[..^5] + (hash[^5] == 'A' ? 'B' : 'A') + hash[^4..],
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
        db.SaveChanges();
        return owner.PasswordHash;
    }

    public async Task AssertLockedOutAsync(Uri address, string damagedHash)
    {
        using var client = new HttpClient { BaseAddress = address };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        foreach (var (userName, password) in new[] { ("owner", "original"), ("backup", "different") })
        {
            using var login = await client.PostAsJsonAsync("/api/session", new { userName, password }, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, login.StatusCode);
            Assert.IsFalse(login.Headers.TryGetValues("Set-Cookie", out _));
            client.DefaultRequestHeaders.Authorization = Basic(userName, password);
            using var sync = await client.GetAsync(Clipboard, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, sync.StatusCode);
            using var hub = await client.PostAsync(SignalRConstants.HubPath + "/negotiate", null, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, hub.StatusCode);
            client.DefaultRequestHeaders.Authorization = null;
        }
        var owner = host.Owner();
        Assert.AreEqual("owner", owner.UserName);
        Assert.IsTrue(damagedHash.AsSpan().SequenceEqual(owner.PasswordHash));
    }

    public async Task AssertRecoveredAsync(Uri address, string userName, string password)
    {
        using var client = new HttpClient { BaseAddress = address };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        using var login = await client.PostAsJsonAsync("/api/session", new { userName, password }, token);
        Assert.AreEqual(HttpStatusCode.NoContent, login.StatusCode);
        using var denied = await client.GetAsync(Settings, token);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = Basic(userName, password);
        using var blocked = await client.GetAsync(Clipboard, token);
        Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;

        var change = new { userName = "recovered", newPassword = "changed" };
        using var changed = await client.PutAsJsonAsync("/api/account/initial-credentials", change, token);
        Assert.AreEqual(HttpStatusCode.NoContent, changed.StatusCode);
        using var again = await client.PostAsJsonAsync("/api/session", new { change.userName, password = change.newPassword }, token);
        Assert.AreEqual(HttpStatusCode.NoContent, again.StatusCode);
        var settings = await client.GetFromJsonAsync<UserHistorySettings>(Settings, token);
        Assert.IsNotNull(settings);
        Assert.AreEqual(27u, settings.MaxSavedHistoryCount);
        Assert.AreEqual(90u, settings.HistoryRetentionMinutes);
        Assert.IsFalse(settings.ProtectTaggedRecords);
        Assert.IsTrue(settings.ProtectTitledRecords);

        client.DefaultRequestHeaders.Authorization = Basic(change.userName, change.newPassword);
        Assert.AreEqual("attachment", await client.GetStringAsync(Attachment, token));
        var profile = await client.GetFromJsonAsync<ProfileDto>(Clipboard, token);
        using var db = host.OpenDatabase();
        Assert.AreEqual("default_user", db.Users.Single().UserId);
        Assert.AreEqual(db.HistoryRecords.Single(row => row.UserId == "default_user").Hash, profile?.Hash);
    }
}
