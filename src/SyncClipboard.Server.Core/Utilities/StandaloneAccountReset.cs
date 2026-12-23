namespace SyncClipboard.Server.Core.Utilities;

internal sealed class StandaloneAccountReset
{
    private readonly string _pending;

    private StandaloneAccountReset(string pending) => _pending = pending;

    public static StandaloneAccountReset? Claim(string root, string databaseDirectory)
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
        if (!File.Exists(Path.Combine(databaseDirectory, ServerDatabaseFile.Name)))
            throw new InvalidDataException("Cannot reset without an existing server.db. Check the data volume.");

        Validate(request, attributes.Value);
        // Only the winner may reset. Never treat an interrupted request as a new one.
        File.Move(request, pending);
        Validate(pending, File.GetAttributes(pending));
        return new StandaloneAccountReset(pending);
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

    public void Complete((string UserName, string Password) credentials, TextWriter output)
    {
        try
        {
            output.WriteLine($"Reset username: {credentials.UserName}");
            output.WriteLine($"Temporary password: {credentials.Password}");
            output.WriteLine("Sign in to WebUI and confirm your username and change the temporary password before using the server.");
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
