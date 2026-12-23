using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared;
using System.Net;
using System.Net.Http.Json;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class AuthenticationSourceTests
{
    private const string SourceHeader = "X-Test-Authentication-Source";
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    private async Task<HttpClient> StartAsync(WebApplication app)
    {
        app.Use((context, next) =>
        {
            context.Response.Headers[SourceHeader] = AuthenticationSource.GetIpAddress(context)?.ToString();
            return next(context);
        });
        await app.StartAsync(Token);
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-SyncClipboard-Request", "1");
        return client;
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
    public async Task Standalone_DirectConnectionUsesPeerAndIgnoresUntrustedHeaders()
    {
        using var host = new AuthenticationTestHost();
        await using var app = host.Configure("owner", "original", peer: IPAddress.Parse("::ffff:192.0.2.1"));
        using var client = await StartAsync(app);
        await LoginAsync(client, null, "192.0.2.1");
        await LoginAsync(client, "198.51.100.1", "192.0.2.1");
    }

    [TestMethod]
    public async Task Standalone_KnownProxyUsesNearestForwardedAddressAndPreservesCookieScope()
    {
        using var host = new AuthenticationTestHost();
        File.WriteAllText(host.LegacyPath, """{"ForwardedHeaders":{"KnownProxies":["192.0.2.10"]}}""");
        await using var app = host.Configure("owner", "original", peer: IPAddress.Parse("192.0.2.10"));
        using var client = await StartAsync(app);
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
    public async Task Embedded_UsesConnectionPeerEvenForLoopback()
    {
        using var host = new AuthenticationTestHost();
        var path = Path.Combine(host.Root, "embedded.json");
        File.WriteAllText(path, """{"Kestrel":{"Endpoints":{"http":{"Url":"http://127.0.0.1:0"}}}}""");
        var config = new ServerPara(0, host.Root, false, "", "", true, path, false);
        await using var app = Web.ConfigureEmbedded(config,
            db => ServerAccountInitializer.InitializeIfMissing(db, () => ("owner", "original", new AppSettings(), false)));
        using var client = await StartAsync(app);
        await LoginAsync(client, null, "127.0.0.1");
        await LoginAsync(client, "198.51.100.1", "127.0.0.1");
    }

    [TestMethod]
    public void MissingPeer_DoesNotUseRawForwardedHeader()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.1";
        Assert.IsNull(AuthenticationSource.GetIpAddress(context));
    }
}
