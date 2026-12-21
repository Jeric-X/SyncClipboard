using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Controllers;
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
                if (credentials.Length == 2 && Authenticate(credentials[0], credentials[1]) is { } identity)
                {
                    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
                    return Task.FromResult(AuthenticateResult.Success(ticket));
                }
            }
        }

        Response.StatusCode = 401;
        Response.Headers.WWWAuthenticate = "Basic realm=\"SyncClipboard\"";
        return Task.FromResult(AuthenticateResult.Fail("Invalid Authorization Header"));
    }

    private ClaimsIdentity? Authenticate(string name, string password)
    {
        var identity = new ClaimsIdentity("Basic");
        if (checker is DatabaseCredentialChecker credentials)
        {
            if (credentials.Authenticate(name, password) is not { } sessionId)
                return null;

            identity.AddClaim(new Claim(ClaimTypes.Sid, sessionId));

            // Password changes validate the session at commit time and must return their own result.
            var action = Context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
            if (action?.ControllerTypeInfo != typeof(PasswordController))
            {
                var revoked = credentials.GetSessionRevocation(sessionId);
                Response.RegisterForDispose(revoked.Register(Context.Abort));
            }
        }
        else if (!checker.Check(name, password))
        {
            return null;
        }

        identity.AddClaim(new Claim("name", name));
        identity.AddClaim(new Claim(ClaimTypes.Role, "Admin"));
        return identity;
    }
}
