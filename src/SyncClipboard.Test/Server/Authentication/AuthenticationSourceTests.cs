using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class AuthenticationSourceTests
{
    private const string SourceHeader = "X-Test-Authentication-Source";
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    private static WebApplication Configure(AuthenticationTestHost host, bool embedded)
    {
        if (!embedded)
            return host.Configure("owner", "original");

        var path = Path.Combine(host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        var config = new ServerPara(0, host.Root, false, "", "", true, path, false);
        return Web.ConfigureEmbedded(config,
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "original", new AppSettings(), false)));
    }

    private async Task<HttpClient> StartAsync(WebApplication app, string peer)
    {
        var server = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        server.ConfigureEndpointDefaults(endpoint => endpoint.Use(next => connection =>
        {
            connection.RemoteEndPoint = new IPEndPoint(IPAddress.Parse(peer), 12345);
            return next(connection);
        }));

        ObserveSource(app);
        await app.StartAsync(Token);
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        return client;
    }

    private static void ObserveSource(WebApplication app)
    {
        app.Use((context, next) =>
        {
            context.Response.Headers[SourceHeader] = AuthenticationSource.GetIpAddress(context)?.ToString();
            return next(context);
        });
    }

    private async Task<string> LoginAsync(HttpClient client, string? forwardedFor, string expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/session")
        {
            Content = JsonContent.Create(new { userName = "owner", password = "original" })
        };
        if (forwardedFor is not null)
            request.Headers.Add("X-Forwarded-For", forwardedFor);

        using var response = await client.SendAsync(request, Token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.AreEqual(expected, response.Headers.GetValues(SourceHeader).Single());
        return response.Headers.GetValues("Set-Cookie").Single();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DirectConnectionUsesPeerAndIgnoresUntrustedHeaders(bool embedded)
    {
        using var host = new AuthenticationTestHost();
        await using var app = Configure(host, embedded);
        using var client = await StartAsync(app, "::ffff:192.0.2.1");
        await LoginAsync(client, null, "192.0.2.1");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/sync");
        var cookie = await LoginAsync(client, "198.51.100.1", "192.0.2.1");
        Assert.DoesNotContain("; secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("; path=/sync", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task KnownProxyUsesNearestForwardedAddressAndPreservesCookieScope(bool embedded)
    {
        using var host = new AuthenticationTestHost();
        File.WriteAllText(host.LegacyPath, """{"ForwardedHeaders":{"KnownProxies":["192.0.2.10"]}}""");
        await using var app = Configure(host, embedded);
        using var client = await StartAsync(app, "192.0.2.10");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/sync");

        await LoginAsync(client, "203.0.113.1, 198.51.100.2", "198.51.100.2");
        await LoginAsync(client, "::ffff:198.51.100.2", "198.51.100.2");
        var cases = new[] { ("2001:db8::3", "2001:db8::3"), (null, "192.0.2.10"), ("invalid", "192.0.2.10") };
        foreach (var (header, expected) in cases)
        {
            var cookie = await LoginAsync(client, header, expected);
            Assert.Contains("; secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("; path=/sync", cookie, StringComparison.OrdinalIgnoreCase);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LoopbackProxy_ForwardsClientAddressByDefault(bool embedded)
    {
        using var host = new AuthenticationTestHost();
        await using var app = Configure(host, embedded);
        using var client = await StartAsync(app, "127.0.0.1");
        await LoginAsync(client, null, "127.0.0.1");
        await LoginAsync(client, "198.51.100.1", "198.51.100.1");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InvalidProxy_FailsBeforeInitializationAndAllowsCorrectedStartup(bool embedded)
    {
        using var host = new AuthenticationTestHost();
        File.WriteAllText(host.LegacyPath, """{"ForwardedHeaders":{"KnownProxies":["192.0.2.999"]}}""");
        Assert.Throws<FormatException>(() => Configure(host, embedded));
        Assert.IsFalse(File.Exists(Path.Combine(host.Root, "server", "data", "server.db")));

        File.WriteAllText(host.LegacyPath, """{"ForwardedHeaders":{"KnownProxies":["192.0.2.10"]}}""");
        await using var app = Configure(host, embedded);
        using var client = await StartAsync(app, "192.0.2.10");
        await LoginAsync(client, "198.51.100.1", "198.51.100.1");
    }

    [TestMethod]
    [TestCategory("PlatformLinux")]
    [TestCategory("PlatformMacOS")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnixSocketProxy_ForwardsAddressSchemeAndPrefix(bool embedded)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Inconclusive("Requires a Unix domain socket.");

        using var host = new AuthenticationTestHost();
        await using var app = Configure(host, embedded);
        var path = Path.Combine(host.Root, "proxy.sock");
        app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.ListenUnixSocket(path);
        ObserveSource(app);
        await app.StartAsync(Token);

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (_, token) =>
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
                return new NetworkStream(socket);
            }
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/sync");

        var cookie = await LoginAsync(client, "198.51.100.1", "198.51.100.1");
        Assert.Contains("; secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("; path=/sync", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public void MissingPeer_DoesNotUseRawForwardedHeader()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.1";
        Assert.IsNull(AuthenticationSource.GetIpAddress(context));
    }
}
