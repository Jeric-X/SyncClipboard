using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.CredentialChecker;

namespace SyncClipboard.Server.Core;

public class BasicAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    DatabaseCredentialChecker credentials
        ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private TimeSpan _retryAfter;

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        const string prefix = "Basic ";
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var token = header.AsSpan(prefix.Length).Trim();
            var bytes = new byte[token.Length];
            if (Convert.TryFromBase64Chars(token, bytes, out var length))
            {
                var credentials = Encoding.UTF8.GetString(bytes, 0, length).Split(':', 2);
                if (credentials.Length == 2 && Authenticate(credentials[0], credentials[1]) is { } identity)
                {
                    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
                    return Task.FromResult(AuthenticateResult.Success(ticket));
                }
            }
        }

        return Task.FromResult(AuthenticateResult.Fail("Invalid Authorization Header"));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (_retryAfter > TimeSpan.Zero)
        {
            Web.RejectThrottledAuthentication(Response, _retryAfter);
            return Task.CompletedTask;
        }

        Response.Headers.WWWAuthenticate = "Basic realm=\"SyncClipboard\"";
        return base.HandleChallengeAsync(properties);
    }

    private ClaimsIdentity? Authenticate(string name, string password)
    {
        var (account, retryAfter) = credentials.Authenticate(
            AuthenticationSource.GetIpAddress(Context), name, password, useBasicCache: true);
        _retryAfter = retryAfter;
        if (account is null)
            return null;

        var revoked = credentials.GetCredentialRevocation(account.UserId, account.VersionId);
        WebAuthentication.RegisterRevocation(Context, revoked);
        return WebAuthentication.CreateIdentity("Basic", account);
    }
}
