using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Log;
using SyncClipboard.Server.Core.Models;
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
        MigrateLegacyDirectory(env, db, "history", logger);
        // Preserve old uploads separately from the expiring uploads/ store.
        MigrateLegacyDirectory(env, db, "file", logger);
        if (standalone)
        {
            var initializer = provider.GetRequiredService<ServerAccountInitializer>();
            if (reset is null)
                initializer.Initialize(db, root, provider.GetRequiredService<IConfiguration>());
            else
            {
                initializer.Reset(db, reset);
                logger.LogOperation("@local", null, "reset_owner", "success");
            }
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

    private static void MigrateLegacyDirectory(ServerEnvProvider env, ServerDbContext db, string name, ILogger logger)
    {
        var source = Path.Combine(env.GetDataRootPath(), name);
        if (!Directory.Exists(source) && new DirectoryInfo(source).LinkTarget is null)
            return;

        var (owner, target) = GetLegacyDirectoryTarget(env, db, source, name);
        try
        {
            Directory.CreateDirectory(owner);
            Directory.Move(source, target);
        }
        catch (IOException) when (!Directory.Exists(source) && Directory.Exists(target))
        {
            // Another starter moved the directory first.
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Cannot move {source} to {target}. Check permissions and mount points before retrying.", ex);
        }
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Moved legacy directory from {Source} to {Target}.", source, target);
    }

    private static (string Owner, string Target) GetLegacyDirectoryTarget(
        ServerEnvProvider env, ServerDbContext db, string source, string name)
    {
        const string ownerId = HistoryService.HARD_CODED_USER_ID;
        var owner = env.GetUserDir(ownerId);
        var target = Path.Combine(owner, name);
        if (db.Users.Any(user => user.UserId == ownerId && user.Role != UserRole.Owner))
            throw new InvalidDataException($"Cannot migrate {source} into a non-owner account.");

        if (new DirectoryInfo(env.GetPersistentDir()).LinkTarget is not null
            || new DirectoryInfo(owner).LinkTarget is not null)
            throw new IOException($"Cannot move {source} to {target} through a linked user directory.");

        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException($"Both {source} and {target} exist. Reconcile the directories before starting the server.");

        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Move the linked directory from {source} to {target} before starting the server.");

        return (owner, target);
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
