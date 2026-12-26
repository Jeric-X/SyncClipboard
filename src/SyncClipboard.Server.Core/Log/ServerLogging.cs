using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Hosting;
using Serilog.Extensions.Logging;
using SyncClipboard.Server.Core.Services;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Log;

internal static class ServerLogging
{
    // Never render exception messages, request scopes or arbitrary properties into the file.
    private const string Output = "{Timestamp:O} [{Level:u3}] {SourceContext} {Message:lj} {ExceptionType}{NewLine}";

    private static bool IsServerSource(string? category) =>
        category is "MigrationHelper" or "SyncClipboard" or "Serilog.AspNetCore.RequestLoggingMiddleware" ||
        category?.StartsWith("SyncClipboard.", StringComparison.Ordinal) == true;

    internal static void AddServerLogging(this WebApplicationBuilder builder, bool standalone)
    {
        if (!standalone)
            builder.Logging.ClearProviders();

        // Each WebApplication owns and disposes its own logger, including on desktop restarts.
        builder.Services.AddSingleton<Serilog.ILogger>(services =>
        {
            var root = services.GetRequiredService<ServerEnvProvider>().GetDataRootPath();
            // A more specific Logging:Serilog rule can enable framework logs containing raw URLs.
            var config = new LoggerConfiguration()
                .Filter.ByIncludingOnly(e => e.Properties.TryGetValue(Serilog.Core.Constants.SourceContextPropertyName, out var source)
                    && source is ScalarValue { Value: string category } && IsServerSource(category))
                .Enrich.With<ExceptionDetails>();
            try
            {
                var directory = Path.Combine(root, "logs");
                if (!OperatingSystem.IsWindows())
                {
                    const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    Directory.CreateDirectory(root, mode);
                    Directory.CreateDirectory(directory, mode);
                }
                config.WriteTo.File(Path.Combine(directory, "server-.log"), outputTemplate: Output,
                    rollingInterval: RollingInterval.Day, fileSizeLimitBytes: 10 * 1024 * 1024,
                    rollOnFileSizeLimit: true, retainedFileCountLimit: 30);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Cannot open server logs ({ex.GetType().Name}).");
            }
            return config.CreateLogger();
        });
        builder.Services.AddSingleton<DiagnosticContext>();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new SerilogLoggerProvider(sp.GetRequiredService<Serilog.ILogger>()));
        builder.Logging.AddFilter<SerilogLoggerProvider>((category, level) =>
            level >= LogLevel.Information && IsServerSource(category));
    }

    internal static void ConfigureRequestLogging(IApplicationBuilder branch, Func<RouteValueDictionary, string?> getTarget)
    {
        branch.UseSerilogRequestLogging(options =>
        {
            options.Logger = branch.ApplicationServices.GetRequiredService<Serilog.ILogger>();
            options.MessageTemplate = "HTTP {Method} {Route} actor={Actor} target={TargetId} status={StatusCode} in {Elapsed:0.00} ms";
            var defaultLevel = options.GetLevel;
            options.GetLevel = (http, elapsed, exception) =>
                exception is OperationCanceledException && http.RequestAborted.IsCancellationRequested
                    ? LogEventLevel.Information
                    : defaultLevel(http, elapsed, exception);
            options.GetMessageTemplateProperties = (http, _, elapsed, status) =>
            {
                var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
                    ?? (http.Request.Path.StartsWithSegments("/assets") ? "/assets/{*path}" : "<unrouted>");
                var actor = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
                var target = status is 401 or 403 or 404 ? null : getTarget(http.Request.RouteValues);
                return [
                    new("Method", new ScalarValue(http.Request.Method)),
                    new("Route", new ScalarValue(route)),
                    new("Actor", new ScalarValue(LoggerExtensions.ValidId(actor) ?? "@anonymous")),
                    new("TargetId", new ScalarValue(LoggerExtensions.ValidId(target))),
                    new("StatusCode", new ScalarValue(status)),
                    new("Elapsed", new ScalarValue(elapsed))
                ];
            };
        });
    }

    private sealed class ExceptionDetails : ILogEventEnricher
    {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory properties)
        {
            if (logEvent.Exception is not { } exception)
                return;

            // Serilog supplies 500 for every exception. GetLevel marks aborted requests as informational.
            if (exception is OperationCanceledException && logEvent.Level == LogEventLevel.Information &&
                logEvent.Properties.ContainsKey("StatusCode"))
            {
                logEvent.AddOrUpdateProperty(properties.CreateProperty("StatusCode", "canceled"));
                return;
            }

            logEvent.AddPropertyIfAbsent(properties.CreateProperty("ExceptionType", exception.GetType().Name));
            if (exception is Microsoft.AspNetCore.Http.BadHttpRequestException badRequest)
                logEvent.AddOrUpdateProperty(properties.CreateProperty("StatusCode", badRequest.StatusCode));
        }
    }
}
