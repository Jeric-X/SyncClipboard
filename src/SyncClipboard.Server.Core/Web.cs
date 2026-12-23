using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Swagger;
using SyncClipboard.Server.Core.Utilities;
using System.Net;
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
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedPrefix;
            AddKnownProxies(options, builder.Configuration);
        });
        return Configure(builder, useSwagger: false, webRoot);
    }

    private static void AddKnownProxies(ForwardedHeadersOptions options, IConfiguration configuration)
    {
        foreach (var proxy in configuration.GetSection("ForwardedHeaders:KnownProxies").GetChildren())
            options.KnownProxies.Add(IPAddress.Parse(proxy.Value!));
    }

    private static void AddManagementServices(IServiceCollection services)
    {
        services.AddSingleton(provider =>
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var owner = db.Users.AsNoTracking().Single(user => user.UserId == HistoryService.HARD_CODED_USER_ID);
            return new DatabaseCredentialChecker(owner);
        });
        services.AddSingleton<ICredentialChecker>(sp => sp.GetRequiredService<DatabaseCredentialChecker>());
        services.AddScoped<UserHistorySettingsService>();
    }

    private static WebApplication Configure(WebApplicationBuilder builder, bool useSwagger, string? webRoot,
        Action<ServerDbContext>? initializeEmbedded = null)
    {
        var services = builder.Services;
        var standalone = initializeEmbedded is null;
        AddManagementServices(services);

        services.Configure<KestrelServerOptions>(options => options.Limits.MaxRequestBodySize = int.MaxValue);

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
            MigrationHelper.EnsureServerMigrations(app.Services, app.Lifetime, standalone);
            if (initializeEmbedded is not null)
            {
                using var scope = app.Services.CreateScope();
                initializeEmbedded(scope.ServiceProvider.GetRequiredService<ServerDbContext>());
            }
            app.Services.GetRequiredService<DatabaseCredentialChecker>();
        }
        catch
        {
            ((IDisposable)app).Dispose();
            throw;
        }

        if (app.Environment.IsDevelopment() || useSwagger)
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        if (standalone)
        {
            // An invalid forwarded address must not prevent applying the external scheme and path base.
            app.UseForwardedHeaders();
            var addressOptions = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
            AddKnownProxies(addressOptions, app.Configuration);
            app.UseWhen(context => context.Connection.RemoteIpAddress is not null,
                branch => branch.UseForwardedHeaders(addressOptions));
        }

        if (!WebUI.TryMap(app, webRoot ?? Path.Combine(AppContext.BaseDirectory, "wwwroot")))
            app.MapGet("/", () => "Server is running.").RequireAuthorization().ExcludeFromDescription();

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHub<SyncClipboardHub>(Constants.SignalRConstants.HubPath);

        return app;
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

        // Embedded servers have no trusted proxies, even if the host enables automatic forwarding.
        builder.Services.Configure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.None);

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
