using Microsoft.AspNetCore.Mvc;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Hosting;
using Serilog.Extensions.Logging;
using SyncClipboard.Server.Core.Services;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Log;

public static class ServerLogging
{
    // Omit raw exceptions and scopes. Framework messages may contain their own exception details.
    private const string Output =
        "{Timestamp:O} [{Level:u3}] {SourceContext} {Message:lj}{RequestParameters:l} {ExceptionType}{NewLine}";

    internal static void AddServerLogging(this WebApplicationBuilder builder, bool standalone)
    {
        if (!standalone)
            builder.Logging.ClearProviders();

        // Each WebApplication owns and disposes its own logger, including on desktop restarts.
        builder.Services.AddSingleton<Serilog.ILogger>(services =>
        {
            var root = services.GetRequiredService<ServerEnvProvider>().GetDataRootPath();
            return CreateLogger(root);
        });
        builder.Services.Configure<MvcOptions>(options => options.Filters.Add<RequestParameterFilter>());
        builder.Services.AddSingleton<DiagnosticContext>();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new SerilogLoggerProvider(sp.GetRequiredService<Serilog.ILogger>()));
        builder.Logging.AddFilter<SerilogLoggerProvider>(null, LogLevel.Information);
    }

    // Configuration can fail before the host owns a logger, or after it has already been disposed.
    public static void LogStartupFailure(string contentRoot, Exception error)
    {
        try
        {
            using var logger = CreateLogger(Path.Combine(contentRoot, "server"));
            logger.Error(error, "Failed to start SyncClipboard Server");
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
        }
    }

    private static Logger CreateLogger(string root)
    {
        // Keep framework request URLs out of the file even if the host enables verbose logging.
        var config = new LoggerConfiguration()
            .MinimumLevel.Warning()
            .MinimumLevel.Override("SyncClipboard", LogEventLevel.Information)
            .MinimumLevel.Override("MigrationHelper", LogEventLevel.Information)
            .MinimumLevel.Override("Serilog.AspNetCore.RequestLoggingMiddleware", LogEventLevel.Information)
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
            config.WriteTo.Fallible(sink => sink.File(Path.Combine(directory, "server-.log"), outputTemplate: Output,
                rollingInterval: RollingInterval.Day, fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true, retainedFileCountLimit: 30), new FileFailureListener());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFailure(ex);
        }
        return config.CreateLogger();
    }

    private sealed class FileFailureListener : ILoggingFailureListener
    {
        private int _reported;

        public void OnLoggingFailed(object sender, LoggingFailureKind kind, string message,
            IReadOnlyCollection<LogEvent>? events, Exception? exception)
        {
            if (Interlocked.Exchange(ref _reported, 1) == 0)
                ReportFailure(exception);
        }
    }

    private static void ReportFailure(Exception? error)
    {
        Console.Error.WriteLine($"Cannot write server logs ({error?.GetType().Name ?? "unknown error"}).");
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
