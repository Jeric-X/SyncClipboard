using System.Security.AccessControl;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Server.Core.CredentialChecker;

public static class StandaloneCredentials
{
    // Old Basic authentication splits on every colon, and a null password falls back to "admin".
    private const string MigratedPassword = ":migrated:";

    public static FileCredentialChecker Open(string directory, IConfiguration configuration,
        Func<string, string?> getEnvironment)
    {
        string? importedPassword = null;
        var checker = FileCredentialChecker.Open(directory, () =>
        {
            var name = getEnvironment("SYNCCLIPBOARD_INITIAL_USERNAME");
            var password = getEnvironment("SYNCCLIPBOARD_INITIAL_PASSWORD");
            if (name is not null || password is not null)
                return (name, password, false);

            name = getEnvironment("SYNCCLIPBOARD_USERNAME");
            password = getEnvironment("SYNCCLIPBOARD_PASSWORD");
            // The old host ignored both variables unless both were non-empty.
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(password))
            {
                name = configuration["AppSettings:UserName"] ?? "admin";
                password = configuration["AppSettings:Password"];
                if (password == MigratedPassword)
                    throw new InvalidDataException("Restore server-settings.json. The old password was already migrated.");

                importedPassword = password;
            }

            return (name, password, true);
        });

        if (importedPassword is not null)
            RemoveImportedPassword(Path.Combine(directory, "appsettings.json"), importedPassword);

        if (checker.PasswordChangeRequired)
            Console.Error.WriteLine("Change the password and remove any legacy credentials " +
                "from environment variables, mounted configuration files and backups.");

        return checker;
    }

    private static void RemoveImportedPassword(string path, string password)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == 0)
            {
                var json = Encoding.UTF8.GetBytes(File.ReadAllText(path));
                if (FindPassword(json, password) is { } range)
                {
                    ReplacePassword(path, json, range);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // A bind mount can reject replacement even when the file looks writable.
        }

        Console.Error.WriteLine("Credentials saved. Remove the legacy AppSettings password from the external configuration.");
    }

    private static FileStream CreateTemporaryFile(string path, string temporary)
    {
        if (OperatingSystem.IsWindows())
        {
            // Protect other secrets in the temporary copy before writing any bytes.
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            return new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, security);
        }

        return new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }

    private static void ReplacePassword(string path, byte[] json, Range range)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            using (var file = CreateTemporaryFile(path, temporary))
            {
                file.Write(json.AsSpan(0, range.Start.Value));
                JsonSerializer.Serialize(file, MigratedPassword);
                file.Write(json.AsSpan(range.End.Value));
                file.Flush(true);
            }
            File.Replace(temporary, path, null);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // Replace only the imported value, preserving comments, trailing commas and unrelated passwords.
    private static Range? FindPassword(byte[] json, string password)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        bool inAppSettings = false;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;

            var key = reader.GetString()!;
            if (reader.CurrentDepth == 1)
                inAppSettings = key.Equals("AppSettings", StringComparison.OrdinalIgnoreCase);

            if ((reader.CurrentDepth == 2 && inAppSettings && key.Equals("Password", StringComparison.OrdinalIgnoreCase))
                || (reader.CurrentDepth == 1 && key.Equals("AppSettings:Password", StringComparison.OrdinalIgnoreCase)))
            {
                if (!reader.Read() || reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    return null;

                // The JSON configuration provider exposes numbers and booleans as text too.
                var start = (int)reader.TokenStartIndex;
                if (JsonElement.ParseValue(ref reader).ToString() == password)
                    return start..(int)reader.BytesConsumed;
            }
        }
        return null;
    }
}
