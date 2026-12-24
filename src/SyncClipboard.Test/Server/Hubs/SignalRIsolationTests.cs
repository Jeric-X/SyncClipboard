using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
using System.Net.Http.Json;
using System.Text;
using System.Threading.Channels;

namespace SyncClipboard.Test.Server.Hubs;

[TestClass]
public class SignalRIsolationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ProfileAndHistoryChanges_ReachOnlyTheUsersConnectionsAcrossReconnects()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationTokenSource.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        using var host = new AuthenticationTestHost();
        await using var app = ConfigureUsers(host);
        await app.StartAsync(token);
        await using var owner1 = new Client(app, "owner");
        await using var owner2 = new Client(app, "owner");
        await using var member1 = new Client(app, "default_user");
        await using var member2 = new Client(app, "default_user");
        Client[] clients = [owner1, owner2, member1, member2];
        foreach (var client in clients)
            await client.ConnectAsync(token);

        async Task CheckDelivery(string ownerText, string memberText)
        {
            await owner1.PublishAsync(ownerText, token);
            await member1.PublishAsync(memberText, token);

            // SignalR preserves send order. End the batch on every connection without a timing-based silence check.
            var hub = app.Services.GetRequiredService<IHubContext<SyncClipboardHub>>();
            await hub.Clients.All.SendAsync("BatchEnd", token);
            await owner1.AssertBatchAsync(ownerText, token);
            await owner2.AssertBatchAsync(ownerText, token);
            await member1.AssertBatchAsync(memberText, token);
            await member2.AssertBatchAsync(memberText, token);
        }

        await CheckDelivery("owner before", "member before");
        await owner2.Hub.StopAsync(token);
        await member2.Hub.StopAsync(token);
        await owner2.ConnectAsync(token);
        await member2.ConnectAsync(token);
        await CheckDelivery("owner after", "member after");
    }

    private static WebApplication ConfigureUsers(AuthenticationTestHost host)
    {
        host.Open("owner", "secret");
        using var db = host.OpenDatabase();
        var owner = db.Users.Single();
        owner.PasswordChangeRequired = false;
        var member = new UserEntity
        {
            UserId = "Member_20",
            UserName = "default_user",
            PasswordHash = DatabaseCredentialChecker.HashInitialPassword("default_user", "secret"),
            PasswordChangeRequired = false
        };
        db.Users.Add(member);
        db.UserHistorySettings.Add(new UserHistorySettingsEntity { UserId = member.UserId });
        db.SaveChanges();

        // Select one of two real Basic credential checkers only in this test host.
        var ownerCredentials = new DatabaseCredentialChecker(owner);
        var memberCredentials = new DatabaseCredentialChecker(member);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = host.Root });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR(options => options.AddFilter(new ConnectionReady()));
        builder.Services.AddHttpContextAccessor();
        builder.Host.ConfigureContainer<IServiceCollection>((_, services) =>
        {
            services.AddTransient(provider =>
            {
                var request = provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request;
                return request?.Headers.Authorization.ToString() == Basic(member.UserName) ? memberCredentials : ownerCredentials;
            });
            services.AddTransient<ICredentialChecker>(provider => provider.GetRequiredService<DatabaseCredentialChecker>());
        });
        return Web.ConfigureStandalone(builder, _ => null);
    }

    private static string Basic(string name) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:secret"));

    private sealed class ConnectionReady : IHubFilter
    {
        public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
        {
            await next(context);
            await context.Hub.Clients.Caller.SendAsync("Ready", context.Context.ConnectionAborted);
        }
    }

    private sealed class Client : IAsyncDisposable
    {
        private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
        private readonly HttpClient _http;
        public HubConnection Hub { get; }

        public Client(WebApplication app, string name)
        {
            _http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            _http.DefaultRequestHeaders.Add("Authorization", Basic(name));
            Hub = new HubConnectionBuilder().WithUrl(new Uri(_http.BaseAddress, SignalRConstants.HubPath),
                options => options.Headers["Authorization"] = Basic(name)).Build();
            Hub.On("Ready", () => _events.Writer.TryWrite("ready"));
            Hub.On("BatchEnd", () => _events.Writer.TryWrite("end"));
            Hub.On<ProfileDto>(nameof(ISyncClipboardClient.RemoteProfileChanged), p => _events.Writer.TryWrite("profile:" + p.Text));
            Hub.On<HistoryRecordDto>(nameof(ISyncClipboardClient.RemoteHistoryChanged), h => _events.Writer.TryWrite("history:" + h.Text));
        }

        public async Task ConnectAsync(CancellationToken token)
        {
            await Hub.StartAsync(token);
            Assert.AreEqual("ready", await _events.Reader.ReadAsync(token));
        }

        public async Task PublishAsync(string text, CancellationToken token)
        {
            var profile = await new TextProfile(text).ToProfileDto(token);
            using var response = await _http.PutAsJsonAsync("/SyncClipboard.json", profile, token);
            response.EnsureSuccessStatusCode();
        }

        public async Task AssertBatchAsync(string text, CancellationToken token)
        {
            List<string> changes = [];
            while (await _events.Reader.ReadAsync(token) is { } message && message != "end")
                changes.Add(message);
            CollectionAssert.AreEquivalent(new[] { "profile:" + text, "history:" + text }, changes);
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await Hub.DisposeAsync();
        }
    }
}
