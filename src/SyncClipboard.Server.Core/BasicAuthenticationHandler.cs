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
    ICredentialChecker checker
        ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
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
                if (credentials.Length == 2 && checker.Check(credentials[0], credentials[1]))
                {
                    var claims = new[] { new Claim("name", credentials[0]), new Claim(ClaimTypes.Role, "Admin") };
                    var identity = new ClaimsIdentity(claims, "Basic");
                    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
                    return Task.FromResult(AuthenticateResult.Success(ticket));
                }
            }
        }

        Response.StatusCode = 401;
        Response.Headers.WWWAuthenticate = "Basic realm=\"SyncClipboard\"";
        return Task.FromResult(AuthenticateResult.Fail("Invalid Authorization Header"));
    }
}
