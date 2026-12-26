namespace SyncClipboard.Server.Core.Utilities;

internal sealed class StandaloneAccountReset : IDisposable
{
    private readonly string _pending;
    private readonly ILogger _logger;
    private string? _ownerId;

    private StandaloneAccountReset(string pending, ILogger logger)
    {
        _pending = pending;
        _logger = logger;
    }

    public void Dispose()
    {
        if (_ownerId is null)
            _logger.LogAccountOperation("@local", null, "reset_owner", "failed", "operation_failed");
        else
            _logger.LogAccountOperation("@local", _ownerId, "reset_owner", "success");
    }

    public static StandaloneAccountReset? Claim(string root, string databaseDirectory, ILogger logger)
    {
        var request = Path.Combine(root, "reset-password");
        var pending = request + ".pending";
        // Check in this order so a concurrent rename cannot make both paths appear absent.
        var attributes = Attributes(request);
        if (Attributes(pending) is not null)
            throw new IOException("Reset in progress or interrupted. Stop the server before removing reset-password.pending. " +
                "Create a new empty reset-password file if you need to reset again.");
        if (attributes is null)
            return null;

        try
        {
            ClaimRequest(request, pending, attributes.Value, databaseDirectory);
            return new StandaloneAccountReset(pending, logger);
        }
        catch (Exception ex)
        {
            if (ex is InvalidDataException)
                logger.LogAccountOperation("@local", null, "reset_owner", "denied", "invalid_reset_request");
            else
                logger.LogAccountOperation("@local", null, "reset_owner", "failed", "operation_failed");
            throw;
        }
    }

    private static void ClaimRequest(string request, string pending, FileAttributes attributes, string databaseDirectory)
    {
        if (!File.Exists(Path.Combine(databaseDirectory, ServerDatabaseFile.Name)))
            throw new InvalidDataException("Cannot reset without an existing server.db. Check the data volume.");

        Validate(request, attributes);
        // Only the winner may reset. Never treat an interrupted request as a new one.
        File.Move(request, pending);
        Validate(pending, File.GetAttributes(pending));
    }

    private static FileAttributes? Attributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static void Validate(string path, FileAttributes attributes)
    {
        const string error = "reset-password must be an empty regular file, not a directory or link.";
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException(error);

        // Opening both ends avoids blocking on a Unix FIFO. Do not read or write its contents.
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (!file.CanSeek || file.Length != 0)
            throw new InvalidDataException(error);
    }

    public void Complete(string ownerId, (string UserName, string Password) credentials, TextWriter output)
    {
        // The database commit stands even if printing the credentials fails.
        _ownerId = ownerId;
        try
        {
            output.WriteLine($"Reset username: {credentials.UserName}");
            output.WriteLine($"Temporary password: {credentials.Password}");
            output.WriteLine("Sign in to WebUI and change the temporary password before using the server.");
            output.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new IOException("Credentials were reset but could not be displayed. Create reset-password again.");
        }
        finally
        {
            File.Delete(_pending);
        }
    }
}
