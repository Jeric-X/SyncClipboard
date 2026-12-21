using Microsoft.Data.Sqlite;

namespace SyncClipboard.Server.Core.Utilities;

internal static class ServerDatabaseFile
{
    public const string Name = "server.db";

    public static void MigrateLegacyDatabase(string directory, ILogger logger)
    {
        var target = Path.Combine(directory, Name);
        var source = Path.Combine(directory, "history.db");
        if (File.Exists(target) || !File.Exists(source))
            return;

        if (HasJournalFiles(target))
            throw new IOException("Found SQLite journal files without server.db. Restore the database before upgrading.");

        // Recover interrupted transactions and flush committed WAL pages before copying or renaming the file.
        PrepareForCopy(source);
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(source, temporary);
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

    private static void WriteDowngradeNotice(string path, ILogger logger)
    {
        const string notice = """
            SyncClipboard 服务端数据库降级保护

            当前数据库是上一级目录中的 server.db，请勿删除。本目录中的 history.db.bak 是升级前的数据库备份。
            此目录防止旧版服务端创建空的 history.db，误删已有的历史附件。
            只有确认升级后数据没有丢失，并且确定以后不会降级，才可以自行删除整个目录及其中的备份。

            SyncClipboard server database downgrade protection

            Do not delete server.db in the parent directory. It is the active database.
            This directory holds the pre-upgrade backup, history.db.bak, and prevents older servers
            from creating an empty history.db and deleting existing history attachments.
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

    private static void PrepareForCopy(string source)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
        using (var connection = new SqliteConnection(connectionString))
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

    private static bool HasJournalFiles(string path) =>
        File.Exists(path + "-wal") || File.Exists(path + "-journal") || File.Exists(path + "-shm");
}
