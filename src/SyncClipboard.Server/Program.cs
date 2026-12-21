using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;

namespace SyncClipboard.Server;

public class Program
{
    private const string ENV_VAR_USERNAME = "SYNCCLIPBOARD_USERNAME";
    private const string ENV_VAR_PASSWORD = "SYNCCLIPBOARD_PASSWORD";
    private const string ENV_VAR_RELOAD_ON_CHANGE = "ASPNETCORE_hostBuilder__reloadConfigOnChange";

    public static void Main(string[] args)
    {
        Console.WriteLine("Starting SyncClipboard Server...");
        var reloadOnChangeEnvStr = Environment.GetEnvironmentVariable(ENV_VAR_RELOAD_ON_CHANGE);
        if (string.IsNullOrEmpty(reloadOnChangeEnvStr))
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_hostBuilder__reloadConfigOnChange", "false");
        }

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                Args = args
            }
        );

        EnsureAppSettingsExists(builder.Environment.ContentRootPath, builder.Configuration);

        var credentials = FileCredentialChecker.Open(builder.Environment.ContentRootPath,
            Environment.GetEnvironmentVariable("SYNCCLIPBOARD_INITIAL_USERNAME"),
            Environment.GetEnvironmentVariable("SYNCCLIPBOARD_INITIAL_PASSWORD"));
        builder.Services.AddSingleton<ICredentialChecker>(credentials ?? GetLegacyCredentials(builder.Configuration));
        builder.Services.Configure<AppSettings>(builder.Configuration.GetSection(nameof(AppSettings)));
        var app = Web.Configure(builder);
        app.Run();
    }

    private static ICredentialChecker GetLegacyCredentials(ConfigurationManager configuration)
    {
        var userName = Environment.GetEnvironmentVariable(ENV_VAR_USERNAME);
        var password = Environment.GetEnvironmentVariable(ENV_VAR_PASSWORD);
        if (!string.IsNullOrEmpty(userName) && !string.IsNullOrEmpty(password))
            return new StaticCredentialChecker(userName, password);

        if (!string.IsNullOrEmpty(configuration["AppSettings:UserName"]) &&
            !string.IsNullOrEmpty(configuration["AppSettings:Password"]))
            return new LegacyCredentialChecker(configuration);

        throw new InvalidDataException("Set SYNCCLIPBOARD_INITIAL_USERNAME and SYNCCLIPBOARD_INITIAL_PASSWORD on first start.");
    }

    private sealed class LegacyCredentialChecker(IConfiguration configuration) : ICredentialChecker
    {
        public bool Check(string name, string password) =>
            name.Length > 0 && password.Length > 0 &&
            name == configuration["AppSettings:UserName"] && password == configuration["AppSettings:Password"];
    }

    private static void EnsureAppSettingsExists(string contentRootPath, ConfigurationManager configurationManager)
    {
        var targetAppSettingsPath = Path.Combine(contentRootPath, "appsettings.json");

        if (!File.Exists(targetAppSettingsPath))
        {
            var programDirectory = AppContext.BaseDirectory;
            var defaultAppSettingsPath = Path.Combine(programDirectory, "appsettings.json");

            if (!File.Exists(defaultAppSettingsPath))
            {
                Console.WriteLine($"Error: default appsettings.json not found at {defaultAppSettingsPath}");
                throw new FileNotFoundException("Error: default appsettings.json not found", defaultAppSettingsPath);
            }

            try
            {
                File.Copy(defaultAppSettingsPath, targetAppSettingsPath);
                // Reload the new file without changing environment or command-line configuration priority.
                ((IConfigurationRoot)configurationManager).Reload();
                Console.WriteLine($"Copied default appsettings.json to {targetAppSettingsPath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to copy appsettings.json: {ex.Message}");
                throw;
            }
        }
    }
}
