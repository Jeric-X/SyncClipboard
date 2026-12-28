using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.Log;

namespace SyncClipboard.Server;

public class Program
{
    private const string ENV_VAR_RELOAD_ON_CHANGE = "ASPNETCORE_hostBuilder__reloadConfigOnChange";

    public static void Main(string[] args)
    {
        Console.WriteLine("Starting SyncClipboard Server...");
        var reloadOnChangeEnvStr = Environment.GetEnvironmentVariable(ENV_VAR_RELOAD_ON_CHANGE);
        if (string.IsNullOrEmpty(reloadOnChangeEnvStr))
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_hostBuilder__reloadConfigOnChange", "false");
        }

        var builder = WebApplication.CreateBuilder(args);
        var contentRoot = builder.Environment.ContentRootPath;
        WebApplication app;
        try
        {
            EnsureAppSettingsExists(contentRoot, builder.Configuration);
            app = Web.ConfigureStandalone(builder, Environment.GetEnvironmentVariable);
        }
        catch (Exception ex)
        {
            ServerLogging.LogStartupFailure(contentRoot, ex);
            Console.Error.WriteLine($"Failed to configure SyncClipboard Server: {ex.Message}");
            Environment.ExitCode = 1;
            return;
        }

        var started = app.Lifetime.ApplicationStarted;
        try
        {
            app.Run();
        }
        catch (Exception ex) when (!started.IsCancellationRequested)
        {
            ServerLogging.LogStartupFailure(contentRoot, ex);
            throw;
        }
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
