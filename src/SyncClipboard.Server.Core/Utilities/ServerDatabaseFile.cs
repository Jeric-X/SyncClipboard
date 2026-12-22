using Microsoft.Data.Sqlite;
using SyncClipboard.Server.Core.Services;
using System.Runtime.Versioning;

namespace SyncClipboard.Server.Core.Utilities;

internal static class ServerDatabaseFile
{
    public const string Name = "server.db";

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    public static void Prepare(ServerEnvProvider env, ILogger logger, bool standalone)
    {
        var directory = env.GetDbDir();
        var target = Path.Combine(directory, Name);
        var source = Path.Combine(directory, "history.db");
        if (File.Exists(target))
            return;

        if (!File.Exists(source))
        {
            if (standalone && !OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(env.GetDataRootPath(), PrivateDirectory);
                Directory.CreateDirectory(directory, PrivateDirectory);
                CreatePrivateDatabase(target);
            }
            return;
        }

        if (HasJournalFiles(target))
            throw new IOException("Found SQLite journal files without server.db. Restore the database before upgrading.");

        // Recover interrupted transactions and flush committed WAL pages before copying or renaming the file.
        PrepareForCopy(source);
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (standalone && !OperatingSystem.IsWindows())
            {
                // File.Copy would inherit the old history database's potentially broader permissions.
                using var input = File.OpenRead(source);
                using var output = CreatePrivateFile(temporary);
                input.CopyTo(output);
            }
            else
            {
                File.Copy(source, temporary);
            }
            if (standalone)
                MarkLegacyUpgrade(temporary);
            File.Move(temporary, target);
        }
        finally
        {
            File.Delete(temporary);
        }

        // Stage the backup beside the original so the final directory also blocks older servers
        // from creating an empty history.db and deleting attachments as orphans.
        var staging = $"{source}.{Guid.NewGuid():N}.backup";
        try
        {
            if (standalone && !OperatingSystem.IsWindows())
                Directory.CreateDirectory(staging, PrivateDirectory);
            else
                Directory.CreateDirectory(staging);
            File.Move(source, Path.Combine(staging, "history.db.bak"));
            Directory.Move(staging, source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(ex, "Could not finish archiving history.db. Using server.db. Check {Staging} before downgrading.", staging);
            return;
        }

        WriteDowngradeNotice(source, logger);
        logger.LogInformation("Migrated history.db to server.db. Original database retained in history.db/history.db.bak.");
    }

    [UnsupportedOSPlatform("windows")]
    private static FileStream CreatePrivateFile(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        UnixCreateMode = PrivateFile
    });

    [UnsupportedOSPlatform("windows")]
    private static void CreatePrivateDatabase(string path)
    {
        try
        {
            CreatePrivateFile(path).Dispose();
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another starter created the database first.
            return;
        }

        // EF skips its usual WAL setup when the database file already exists.
        using var connection = CreateConnection(path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        command.ExecuteNonQuery();
    }

    private static void WriteDowngradeNotice(string path, ILogger logger)
    {
        const string notice = """
            SyncClipboard 服务端数据库降级保护

            当前数据库是上一级目录中的 server.db，请勿删除。本目录中的 history.db.bak 是升级前的数据库备份。
            降级前请停服，恢复原数据库和配置。若历史附件已迁移，将 server/users/default_user/history 移回 server/history。
            恢复前请保留现有文件，避免覆盖同名目录。
            只有确认升级后数据没有丢失，并且确定以后不会降级，才可以自行删除整个目录及其中的备份。

            SyncClipboard server database downgrade protection

            Do not delete server.db in the parent directory. It is the active database.
            This directory holds the pre-upgrade database backup, history.db.bak.
            Stop the server before downgrading. Restore the original database and configuration.
            If attachments were moved, move server/users/default_user/history back to server/history.
            Preserve existing files and do not overwrite a conflicting directory.
            You may delete this entire directory and its backup only after confirming that no data
            was lost during the upgrade and that you will not downgrade.
            """;
        try
        {
            using var file = new FileStream(Path.Combine(path, "NOTICE.txt"), FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(file);
            writer.WriteLine(notice);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not write the downgrade notice in the history.db directory.");
        }
    }

    private static SqliteConnection CreateConnection(string path) => new(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false
    }.ToString());

    private static void PrepareForCopy(string source)
    {
        using (var connection = CreateConnection(source))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check";
            if (command.ExecuteScalar() is not "ok")
                throw new InvalidDataException("The history database failed its integrity check.");

            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            if (command.ExecuteScalar() is not 0L)
                throw new IOException("Could not checkpoint history.db. Stop other instances before upgrading.");
        }

        if (HasJournalFiles(source))
            throw new IOException("SQLite journal files are still present. Close history.db before upgrading.");
    }

    // Publish the origin with the copy, even if startup stops before archival or account creation.
    private static void MarkLegacyUpgrade(string path)
    {
        using (var connection = CreateConnection(path))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // Only trust markers written by this migration, never a table supplied in the source file.
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'PendingLegacyAccountImport'";
            if (command.ExecuteScalar() is 1L)
                throw new InvalidDataException("Unexpected account migration marker in history.db.");

            if (IsLegacyHistoryDatabase(command))
            {
                command.CommandText = "CREATE TABLE PendingLegacyAccountImport (Id INTEGER PRIMARY KEY)";
                command.ExecuteNonQuery();
            }
        }

        if (HasJournalFiles(path))
            throw new IOException("Could not finish preparing the migrated server database.");
    }

    private static bool IsLegacyHistoryDatabase(SqliteCommand command)
    {
        // Check before EF creates these tables. A valid legacy database may have no history rows.
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_schema
            WHERE type = 'table' AND name IN ('HistoryRecords', '__EFMigrationsHistory')
            """;
        if (command.ExecuteScalar() is not 2L)
            return false;

        command.CommandText = "SELECT 1 FROM __EFMigrationsHistory WHERE MigrationId = '20251105014242_Init'";
        return command.ExecuteScalar() is 1L;
    }

    private static bool HasJournalFiles(string path) =>
        File.Exists(path + "-wal") || File.Exists(path + "-journal") || File.Exists(path + "-shm");
}
