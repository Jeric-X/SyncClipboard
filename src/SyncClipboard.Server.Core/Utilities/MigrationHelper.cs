using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Services.History;

namespace SyncClipboard.Server.Core.Utilities;

public static class MigrationHelper
{
    public static void ApplyMigrations(IServiceProvider services, ILogger logger, bool standalone = false)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        var env = provider.GetRequiredService<ServerEnvProvider>();
        var root = provider.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        var reset = standalone ? StandaloneAccountReset.Claim(root, env.GetDbDir()) : null;
        ServerDatabaseFile.Prepare(env, logger, standalone);
        var db = provider.GetRequiredService<ServerDbContext>();
        MigrateSchema(db, logger);
        MigrateHistoryDirectory(env, logger);
        MigrateCurrentClipboard(env, logger);
        if (standalone)
        {
            var initializer = provider.GetRequiredService<ServerAccountInitializer>();
            if (reset is null)
                initializer.Initialize(db, root, provider.GetRequiredService<IConfiguration>());
            else
                initializer.Reset(db, reset);
        }
    }

    private static void MigrateSchema(ServerDbContext db, ILogger logger)
    {
        var clearLock = Environment.GetEnvironmentVariable("CLEAR_SQLITE_LOCK");
        if (!string.IsNullOrEmpty(clearLock) && clearLock.Equals("true", StringComparison.OrdinalIgnoreCase) && db.Database.IsSqlite())
        {
            try
            {
                db.Database.ExecuteSqlRaw("DELETE FROM __EFMigrationsLock;");
                logger.LogInformation("Cleared __EFMigrationsLock table as requested.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to clear __EFMigrationsLock");
            }
        }
        var pendingMigrations = db.Database.GetPendingMigrations();
        if (pendingMigrations.Any())
        {
            db.Database.Migrate();
            logger.LogInformation("Database migrations applied successfully.");
        }
        else
        {
            logger.LogInformation("Database is up to date. No migrations were applied.");
        }
    }

    private static void MigrateCurrentClipboard(ServerEnvProvider env, ILogger logger)
    {
        var source = Path.Combine(env.GetDataRootPath(), CurrentClipboardStore.FileName);
        if (!File.Exists(source))
            return;

        var directory = env.GetUserDir(HistoryService.HARD_CODED_USER_ID);
        var target = Path.Combine(directory, CurrentClipboardStore.FileName);
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException($"Both {source} and {target} exist. Reconcile them before starting the server.");

        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Move the linked clipboard file from {source} to {target} before starting the server.");

        Directory.CreateDirectory(directory);
        File.Move(source, target);
        logger.LogInformation("Moved the legacy clipboard to the owner's directory.");
    }

    private static void MigrateHistoryDirectory(ServerEnvProvider env, ILogger logger)
    {
        var source = Path.Combine(env.GetDataRootPath(), "history");
        var target = env.GetHistoryPersistentDir();
        if (!Directory.Exists(source))
            return;

        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException($"Both {source} and {target} exist. Reconcile the directories before starting the server.");

        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Move the linked history directory from {source} to {target} before starting the server.");

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            Directory.Move(source, target);
        }
        catch (IOException) when (!Directory.Exists(source) && Directory.Exists(target))
        {
            // Another starter moved the directory first.
            return;
        }
        catch (IOException ex)
        {
            throw new IOException($"Cannot move {source} to {target}. Check permissions and mount points before retrying.", ex);
        }
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Moved legacy history attachments from {Source} to {Target}.", source, target);
    }

    public static void EnsureServerMigrations(IServiceProvider services, IHostApplicationLifetime lifetime, bool standalone)
    {
        var cts = new CancellationTokenSource();
        lifetime.ApplicationStopping.Register(cts.Cancel);

        // Resolve logger from a scope so we can use DI logger
        using var scope = services.CreateScope();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("MigrationHelper");

        var bgTask = StartLogHeartbeatAsync(logger, cts.Token);

        try
        {
            ApplyMigrations(services, logger, standalone);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to apply server migrations");
            throw;
        }
        finally
        {
            cts.Cancel();
        }
    }

    private static Task StartLogHeartbeatAsync(ILogger logger, CancellationToken token)
    {
        var bgTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                logger.LogInformation("Migrating");
                try
                {
                    await Task.Delay(2000, token);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }, token);

        bgTask.ContinueWith(t =>
        {
            logger?.LogError(t.Exception, "Heartbeat task faulted");
        }, TaskContinuationOptions.OnlyOnFaulted);
        return bgTask;
    }
}
