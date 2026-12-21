using Microsoft.Data.Sqlite;

namespace SyncClipboard.Server.Core.Utilities;

internal static class ServerDatabaseFile
{
    public const string Name = "server.db";

    public static void MigrateLegacyDatabase(string directory, ILogger logger)
    {
        var target = Path.Combine(directory, Name);
        var source = Path.Combine(directory, "history.db");
        if (File.Exists(target))
        {
            // Retry after an interruption between archiving the old file and creating the downgrade guard.
            if (!Path.Exists(source) && File.Exists(source + ".bak"))
                Directory.CreateDirectory(source);
            return;
        }
        if (!File.Exists(source))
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

        var backup = source + ".bak";
        if (Path.Exists(backup) || HasJournalFiles(backup))
            backup = $"{source}.{Guid.NewGuid():N}.bak";

        try
        {
            File.Move(source, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not rename history.db after migration. Using server.db and leaving history.db in place.");
            return;
        }

        // An older server would otherwise create an empty history.db and delete all attachments as orphans.
        Directory.CreateDirectory(source);
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Migrated history.db to server.db. Original database retained at {Backup}", backup);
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
