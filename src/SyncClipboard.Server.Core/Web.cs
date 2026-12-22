using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Controllers;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Swagger;
using SyncClipboard.Server.Core.Utilities;
using System.Net;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace SyncClipboard.Server.Core;

public class Web
{
    private sealed class ExcludeStandaloneControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Remove(typeof(CredentialsController).GetTypeInfo());
            feature.Controllers.Remove(typeof(AccountController).GetTypeInfo());
            feature.Controllers.Remove(typeof(HistorySettingsController).GetTypeInfo());
        }
    }

    public static WebApplication ConfigureStandalone(WebApplicationBuilder builder,
        Func<string, string?> getEnvironment, TextWriter? output = null, string? webRoot = null)
    {
        builder.Services.AddSingleton(new ServerAccountInitializer(getEnvironment, output));
        builder.Services.AddSingleton(provider =>
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var owner = db.Users.AsNoTracking().Single(user => user.UserId == HistoryService.HARD_CODED_USER_ID);
            return new DatabaseCredentialChecker(owner);
        });
        builder.Services.AddSingleton<ICredentialChecker>(sp => sp.GetRequiredService<DatabaseCredentialChecker>());
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedPrefix;
            foreach (var proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").GetChildren())
                options.KnownProxies.Add(IPAddress.Parse(proxy.Value!));
        });
        builder.Services.AddScoped<UserHistorySettingsService>();
        return Configure(builder, useSwagger: false, standalone: true, webRoot);
    }

    private static WebApplication Configure(WebApplicationBuilder builder, bool useSwagger, bool standalone,
        string? webRoot = null)
    {
        var services = builder.Services;

        services.Configure<KestrelServerOptions>(options => options.Limits.MaxRequestBodySize = int.MaxValue);

        WebAuthentication.Configure(services, standalone);

        var mvc = services.AddControllers()
            .AddJsonOptions(o =>
            {
                o.JsonSerializerOptions.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
            })
            .AddApplicationPart(typeof(SyncClipboardController).Assembly);
        if (!standalone)
            mvc.ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new ExcludeStandaloneControllers()));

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
            if (standalone)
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
            app.UseForwardedHeaders();

        if (!standalone || !WebUI.TryMap(app, webRoot ?? Path.Combine(AppContext.BaseDirectory, "wwwroot")))
            app.MapGet("/", () => "Server is running.").RequireAuthorization().ExcludeFromDescription();

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHub<SyncClipboardHub>(Constants.SignalRConstants.HubPath);

        return app;
    }

    public static async Task<WebApplication> StartAsync(ServerPara serverConfig)
    {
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
        builder.Services.AddSingleton(new UserHistorySettingsEntity
        {
            UserId = HistoryService.HARD_CODED_USER_ID,
            MaxSavedHistoryCount = serverConfig.MaxSavedHistoryCount,
            HistoryRetentionMinutes = serverConfig.HistoryRetentionMinutes,
            ProtectTaggedRecords = serverConfig.ProtectTaggedRecords,
            ProtectTitledRecords = serverConfig.ProtectTitledRecords
        });
        builder.Services.AddSingleton<ICredentialChecker, StaticCredentialChecker>(_ => new StaticCredentialChecker(serverConfig.UserName, serverConfig.Password));
        var app = Configure(builder, serverConfig.DiagnoseMode, standalone: false);
        await app.StartAsync();
        return app;
    }
}
