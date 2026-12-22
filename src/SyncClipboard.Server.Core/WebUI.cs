using Microsoft.Extensions.FileProviders;
using SyncClipboard.Server.Core.Constants;
using System.Text.Encodings.Web;

namespace SyncClipboard.Server.Core;

internal static class WebUI
{
    public static bool TryMap(WebApplication app, string webRoot)
    {
        var index = Path.Combine(webRoot, "index.html");
        if (!File.Exists(index))
            return false;

        var template = File.ReadAllText(index);
        var assets = Path.Combine(webRoot, "assets");
        if (Directory.Exists(assets))
        {
            var provider = new PhysicalFileProvider(assets);
            app.Lifetime.ApplicationStopped.Register(provider.Dispose);
            app.UseStaticFiles(new StaticFileOptions { RequestPath = "/assets", FileProvider = provider });
        }

        Task ServePage(HttpContext context)
        {
            var href = GetBasePath(context.Request);
            var html = template.Replace("<base href=\"/\"", $"<base href=\"{HtmlEncoder.Default.Encode(href)}\"");
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            return context.Response.WriteAsync(html, context.RequestAborted);
        }

        app.MapGet("/", ServePage).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/index.html", (HttpRequest request) =>
            Results.LocalRedirect(GetBasePath(request) + request.QueryString.ToUriComponent()))
            .AllowAnonymous().ExcludeFromDescription();

        // Leave matched endpoints (including 405 responses) and protocol paths to the server.
        app.Use((context, next) => context.GetEndpoint() is null && IsNavigation(context.Request)
            ? ServePage(context)
            : next(context));
        return true;
    }

    private static string GetBasePath(HttpRequest request)
    {
        // Only use the PathBase established by the trusted proxy middleware.
        var prefix = request.PathBase.ToUriComponent().Trim('/');
        return prefix.Length == 0 ? "/" : $"/{prefix}/";
    }

    private static bool IsNavigation(HttpRequest request)
    {
        var path = request.Path;
        if (!HttpMethods.IsGet(request.Method) || Path.HasExtension(path.Value)
            || path.StartsWithSegments("/assets") || path.StartsWithSegments("/api")
            || path.StartsWithSegments("/file") || path.StartsWithSegments("/SyncClipboard.json")
            || path.StartsWithSegments(SignalRConstants.HubPath) || path.StartsWithSegments("/swagger"))
            return false;

        if (request.Headers.TryGetValue("Sec-Fetch-Mode", out var mode) && mode != "navigate")
            return false;

        return request.GetTypedHeaders().Accept?.Any(type =>
            type.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && type.Quality is null or > 0) == true;
    }
}
