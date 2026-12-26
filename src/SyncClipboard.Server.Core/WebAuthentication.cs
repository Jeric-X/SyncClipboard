using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Services;
using System.Security.Claims;

namespace SyncClipboard.Server.Core;

internal static class WebAuthentication
{
    private const string Basic = "BasicAuthentication";
    public const string OwnerRole = "Owner";
    public const string Cookie = "WebCookie";
    public const string CookieOnly = "WebCookieOnly";
    public const string Session = "WebSession";
    public const string Shared = "BasicOrWebCookie";
    public const string CredentialVersionClaim = "credential_version";
    public const string SessionMarker = "X-SyncClipboard-Session";
    public const string PasswordChanged = "password_changed";

    public static ClaimsIdentity CreateIdentity(string scheme, DatabaseCredentialChecker.AuthenticatedAccount account)
    {
        var identity = new ClaimsIdentity(scheme);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, account.UserId));
        identity.AddClaim(new Claim(ClaimTypes.Name, account.UserName));
        identity.AddClaim(new Claim(CredentialVersionClaim, account.VersionId));
        if (account.IsOwner)
            identity.AddClaim(new Claim(ClaimTypes.Role, OwnerRole));
        return identity;
    }

    public static string GetUserId(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("Missing authenticated user ID.");

    public static void Configure(IServiceCollection services)
    {
        // Select authentication per endpoint so Basic cannot challenge a login or a WebUI request.
        var authentication = services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>(Basic, null);
        var authorization = services.AddAuthorizationBuilder()
            .AddDefaultPolicy(Basic, policy => policy.AddAuthenticationSchemes(Basic)
                .RequireAuthenticatedUser().RequireAssertion(CanUseBasic));

        authentication.AddCookie(Cookie, options =>
        {
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = TimeSpan.FromDays(7);
            options.SlidingExpiration = false;
            options.DataProtectionProvider = new EphemeralDataProtectionProvider();
            options.Events.OnValidatePrincipal = ValidateTicket;
            options.Events.OnRedirectToLogin = context => Status(context, StatusCodes.Status401Unauthorized);
            options.Events.OnRedirectToAccessDenied = context => Status(context, StatusCodes.Status403Forbidden);
        });
        services.AddOptions<CookieAuthenticationOptions>(Cookie).Configure<ServerEnvProvider>((options, env) =>
        {
            options.Cookie.Name = GetCookieName(env);
        });

        authentication.AddPolicyScheme(Shared, null, options =>
        {
            // Use exactly one identity. An invalid explicit credential must not fall back to a cookie.
            options.ForwardDefaultSelector = context => context.Request.Headers.ContainsKey("Authorization") ? Basic : Cookie;
        });
        authorization.AddPolicy(Session, policy => RequireWebUser(policy, Cookie, allowInitialPassword: true))
            .AddPolicy(Cookie, policy => RequireWebUser(policy, Cookie, allowInitialPassword: false))
            .AddPolicy(CookieOnly, policy =>
            {
                RequireWebUser(policy, Cookie, allowInitialPassword: false);
                policy.RequireAssertion(context => context.Resource is HttpContext http &&
                    !http.Request.Headers.ContainsKey("Authorization"));
            })
            .AddPolicy(Shared, policy => RequireWebUser(policy, Shared, allowInitialPassword: false));
    }

    private static string GetCookieName(ServerEnvProvider env)
    {
        // Keep the public name stable across restarts without persisting any session or key.
        var path = Path.Combine(env.GetDbDir(), "web-cookie-id");
        if (File.Exists(path) && Guid.TryParseExact(File.ReadAllText(path), "N", out var id))
            return $"sc-{id:N}";

        id = Guid.NewGuid();
        var temporary = $"{path}.{id:N}.tmp";
        try
        {
            File.WriteAllText(temporary, id.ToString("N"));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return $"sc-{id:N}";
    }

    public static bool HasRequestHeader(HttpRequest request) => request.Headers["X-SyncClipboard-Request"] == "1";

    private static bool CanUseBasic(AuthorizationHandlerContext context)
    {
        if (context.Resource is not HttpContext http)
            return false;

        var credentials = http.RequestServices.GetRequiredService<DatabaseCredentialChecker>();
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);

        var allowsLegacySync = context.User.IsInRole(OwnerRole) && http.GetEndpoint()?.Metadata
            .GetMetadata<AllowLegacySyncBeforePasswordChangeAttribute>() is not null;
        return credentials.CanUseBasic(userId, context.User.FindFirstValue(CredentialVersionClaim), allowsLegacySync);
    }

    private static void RequireWebUser(AuthorizationPolicyBuilder policy, string scheme, bool allowInitialPassword)
    {
        policy.AddAuthenticationSchemes(scheme).RequireAuthenticatedUser().RequireAssertion(context =>
        {
            if (context.User.Identity?.AuthenticationType == "Basic")
                return CanUseBasic(context);

            if (!allowInitialPassword && !context.User.HasClaim(PasswordChanged, "true"))
                return false;

            // Cross-origin scripts cannot send this header without a successful CORS preflight.
            return context.Resource is HttpContext { Request: var request } &&
                (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HasRequestHeader(request));
        });
    }

    private static Task ValidateTicket(CookieValidatePrincipalContext context)
    {
        var http = context.HttpContext;
        var credentials = http.RequestServices.GetRequiredService<DatabaseCredentialChecker>();
        var versionId = context.Principal?.FindFirstValue(CredentialVersionClaim);
        var sessionId = context.Principal?.FindFirstValue(ClaimTypes.Sid);
        var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();
        var userId = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var changesCredentials = http.GetEndpoint()?.Metadata.GetMetadata<ChangesCredentialsAttribute>() is not null;
        var revoked = credentials.GetWebSessionRevocation(userId, versionId, sessionId, now, changesCredentials);
        if (revoked.IsCancellationRequested)
        {
            context.RejectPrincipal();
        }
        // Tabs share a cookie. Detect switches before a role or setup policy can mask them with a 403.
        // Direct API callers can omit the WebUI marker.
        else if (http.Request.Headers.TryGetValue(SessionMarker, out var marker) && !IsLogin(http) &&
            (marker.Count != 1 || marker[0] != context.Principal?.FindFirstValue(SessionMarker)))
        {
            context.RejectPrincipal();
            http.Items[SessionMarker] = true;
        }
        else
        {
            RegisterRevocation(http, revoked);
        }
        return Task.CompletedTask;
    }

    // Login reads the current cookie only to replace it, independently of the page that initiated it.
    private static bool IsLogin(HttpContext http)
    {
        var metadata = http.GetEndpoint()?.Metadata;
        return metadata?.GetMetadata<ChangesCredentialsAttribute>() is not null && metadata.GetMetadata<IAuthorizeData>() is null;
    }

    public static void RegisterRevocation(HttpContext http, CancellationToken revoked)
    {
        if (!IsLogin(http))
            http.Response.RegisterForDispose(revoked.Register(http.Abort));
    }

    private static Task Status(RedirectContext<CookieAuthenticationOptions> context, int status)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.HttpContext.Items.ContainsKey(SessionMarker))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return context.Response.WriteAsJsonAsync(new { code = "session_changed" }, context.HttpContext.RequestAborted);
        }
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class AllowLegacySyncBeforePasswordChangeAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class ChangesCredentialsAttribute : Attribute;
