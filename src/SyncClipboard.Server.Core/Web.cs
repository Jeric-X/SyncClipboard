using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Server.Core.Swagger;
using SyncClipboard.Server.Core.Utilities;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace SyncClipboard.Server.Core;

public class Web
{
    public static WebApplication ConfigureStandalone(WebApplicationBuilder builder,
        Func<string, string?> getEnvironment, TextWriter? output = null, string? webRoot = null)
    {
        builder.Services.AddSingleton(new ServerAccountInitializer(getEnvironment, output));
        return Configure(builder, useSwagger: false, webRoot);
    }

    private static void UseProxyHeaders(WebApplication app)
    {
        var externalUrl = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedPrefix
        };
        var source = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
        foreach (var proxy in app.Configuration.GetSection("ForwardedHeaders:KnownProxies").GetChildren())
        {
            var address = IPAddress.Parse(proxy.Value!);
            externalUrl.KnownProxies.Add(address);
            source.KnownProxies.Add(address);
        }

        // Unix sockets rely on filesystem permissions. For IP connections the middleware checks the proxy address.
        app.UseWhen(context => context.Connection.RemoteIpAddress is not null ||
            context.Features.Get<IConnectionSocketFeature>()?.Socket.AddressFamily == AddressFamily.Unix, branch =>
        {
            // An invalid forwarded address must not prevent applying the external scheme and path base.
            branch.UseForwardedHeaders(externalUrl);
            branch.UseForwardedHeaders(source);
        });
    }

    internal static void RejectThrottledAuthentication(HttpResponse response, TimeSpan retryAfter)
    {
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
    }

    private static void AddManagementServices(IServiceCollection services)
    {
        services.AddSingleton(provider =>
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var owner = db.Users.AsNoTracking().Single(user => user.Role == UserRole.Owner);
            return new DatabaseCredentialChecker(owner, provider.GetRequiredService<AuthenticationFailureLimiter>(),
                provider.GetService<IPasswordHasher<string>>(), provider.GetService<TimeProvider>(),
                provider.GetRequiredService<ILogger<DatabaseCredentialChecker>>());
        });
        services.AddSingleton<ICredentialChecker>(sp => sp.GetRequiredService<DatabaseCredentialChecker>());
        services.AddSingleton(provider =>
            new AuthenticationFailureLimiter(provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<ServerSettingsStore>();
        services.AddSingleton<UserAccountService>();
        services.AddSingleton<UserStateService>();
        services.AddScoped<StorageQuotaService>();
        services.AddScoped<UserHistorySettingsService>();
    }

    internal static WebApplication Configure(WebApplicationBuilder builder, bool useSwagger, string? webRoot,
        Action<ServerDbContext>? initializeEmbedded = null)
    {
        var services = builder.Services;
        var standalone = initializeEmbedded is null;
        AddManagementServices(services);

        services.Configure<KestrelServerOptions>(options => options.Limits.MaxRequestBodySize = int.MaxValue);

        // Prevent automatic hosting middleware from consuming headers before our trusted proxy checks.
        services.Configure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.None);
        WebAuthentication.Configure(services);

        services.AddControllers()
            .AddJsonOptions(o =>
            {
                o.JsonSerializerOptions.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
            })
            .AddApplicationPart(typeof(SyncClipboardController).Assembly);

        services.AddMemoryCache();
        services.AddSignalR();

        services.AddDbContext<ServerDbContext>();
        services.AddScoped<HistoryService>();

        // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.OperationFilter<MultipartFormDataOperationFilter>();
            options.OperationFilter<QueryHistoryOperationFilter>();
        });

        services.AddServerProfileEnvProvider();
        services.AddSingleton<CurrentClipboardStore>();
        services.AddSingleton<PendingUploadStore>();
        services.AddSingleton<UserDeletionService>();
        services.AddHostedService(sp => sp.GetRequiredService<UserDeletionService>());
        services.AddHostedService<PendingUploadCleaner>();
        services.AddHostedService<HistoryCleaner>();

        // This is minimal api project, but Swagger use Microsoft.AspNetCore.Mvc.JsonOptions to show enum as string.
        // The real working converter is written in dto definition in form of attribute. 
        services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
        {
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        var app = builder.Build();

        try
        {
            UseProxyHeaders(app);
            MigrationHelper.EnsureServerMigrations(app.Services, app.Lifetime, standalone);
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            initializeEmbedded?.Invoke(db);
            var quotas = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
            quotas.InitializeUsage(scope.ServiceProvider.GetRequiredService<HistoryService>(), app.Lifetime.ApplicationStopping);
            app.Services.GetRequiredService<DatabaseCredentialChecker>();
        }
        catch
        {
            ((IDisposable)app).Dispose();
            throw;
        }

        app.Use(async (http, next) =>
        {
            using var registration = app.Lifetime.ApplicationStopping.Register(http.Abort);
            await next(http);
        });

        if (app.Environment.IsDevelopment() || useSwagger)
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        if (!WebUI.TryMap(app, webRoot ?? Path.Combine(AppContext.BaseDirectory, "wwwroot")))
            app.MapGet("/", () => "Server is running.").RequireAuthorization().ExcludeFromDescription();

        app.Use(LogManagementRequestAsync);
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(UserOperations.TrackRequestAsync);
        app.MapControllers();
        app.MapHub<SyncClipboardHub>(Constants.SignalRConstants.HubPath);

        return app;
    }

    internal static readonly object TargetUserId = new();
    internal static readonly object OperationReason = new();

    // Authorization and request validation can reject a call before the controller runs.
    private static async Task LogManagementRequestAsync(HttpContext http, RequestDelegate next)
    {
        var action = http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        ILogger logger;
        if (action?.ControllerTypeInfo.AsType() == typeof(UserManagementController))
            logger = http.RequestServices.GetRequiredService<ILogger<UserManagementController>>();
        else if (action?.ControllerTypeInfo.AsType() == typeof(StorageController) &&
            action.MethodInfo.Name is nameof(StorageController.SaveLimits) or nameof(StorageController.SaveOverrides))
            logger = http.RequestServices.GetRequiredService<ILogger<StorageController>>();
        else
        {
            await next(http);
            return;
        }

        var status = StatusCodes.Status500InternalServerError;
        try
        {
            await next(http);
            status = http.Response.StatusCode;
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex)
        {
            status = ex.StatusCode;
            throw;
        }
        catch (OperationCanceledException)
        {
            http.Items.TryAdd(OperationReason, "cancelled");
            throw;
        }
        finally
        {
            var actor = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var reason = http.Items[OperationReason] as string ?? status switch
            {
                400 => "invalid_request",
                401 => "unauthorized",
                403 => "forbidden",
                404 => "user_not_found",
                409 => "conflict",
                413 => "request_too_large",
                415 => "unsupported_media_type",
                503 => "storage_unavailable",
                _ => "operation_failed"
            };
            // A committed write stays successful even if the response fails.
            var result = reason is "ok" or "accepted" ? "success" : status is >= 400 and < 500 ? "denied" : "failed";
            logger.LogAccountOperation(actor, http.Items[TargetUserId] as string,
                $"{action.ControllerTypeInfo.Name}.{action.MethodInfo.Name}", result, reason);
        }
    }

    public static WebApplication ConfigureEmbedded(ServerPara serverConfig, Action<ServerDbContext> initialize,
        string? webRoot = null)
    {
        ArgumentNullException.ThrowIfNull(initialize);
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                ContentRootPath = serverConfig.Path,
            }
        );

        if (serverConfig.EnableCustomConfigurationFile)
        {
            var configFile = serverConfig.CustomConfigurationFilePath;
            if (string.IsNullOrEmpty(configFile))
            {
                throw new ArgumentException("CustomConfigurationFilePath is empty");
            }
            builder.Configuration.AddJsonFile(configFile, optional: false, reloadOnChange: true);
        }
        else
        {
            if (serverConfig.EnableHttps)
            {
                var dict = new Dictionary<string, string?>
                {
                    {"Kestrel:Certificates:Default:KeyPath", serverConfig.CertificatePemKeyPath},
                    {"Kestrel:Certificates:Default:Path", serverConfig.CertificatePemPath}
                };
                builder.Configuration.AddInMemoryCollection(dict);
            }

            builder.WebHost.UseKestrel((context, serverOptions) =>
            {
                void OptionAction(ListenOptions options)
                {
                    if (serverConfig.EnableHttps)
                    {
                        options.UseHttps();
                    }
                }
                serverOptions.ListenAnyIP(serverConfig.Port, OptionAction);
            });
        }

        return Configure(builder, serverConfig.DiagnoseMode, webRoot, initialize);
    }
}
