using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Server.Core.CredentialChecker;

public static class StandaloneCredentials
{
    // Old Basic authentication splits on every colon, and a null password falls back to "admin".
    private const string MigratedPassword = ":migrated:";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";

    public static FileCredentialChecker Open(string directory, IConfiguration configuration,
        Func<string, string?> getEnvironment, TextWriter? output = null)
    {
        string? importedPassword = null;
        string? displayName = null;
        string? generatedPassword = null;
        var checker = FileCredentialChecker.Open(directory, () =>
        {
            var name = getEnvironment("SYNCCLIPBOARD_USERNAME");
            var password = getEnvironment("SYNCCLIPBOARD_PASSWORD");
            // The old host ignored both variables unless both were non-empty.
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(password))
                return (name, password);

            var settings = configuration.GetSection("AppSettings");
            if (settings.GetChildren().Any(section => section.Key.Equals("UserName", StringComparison.OrdinalIgnoreCase)
                || section.Key.Equals("Password", StringComparison.OrdinalIgnoreCase)))
            {
                importedPassword = settings["Password"];
                if (string.IsNullOrWhiteSpace(importedPassword) || importedPassword == MigratedPassword)
                    throw new InvalidDataException("Restore server-settings.json or supply the original credentials.");

                return (settings["UserName"] ?? "admin", importedPassword);
            }

            // The server creates its data directory on startup, even with no clipboard history.
            if (Path.Exists(Path.Combine(directory, "server")))
                throw new InvalidDataException(
                    "Existing server data found. Restore server-settings.json or the original credentials.");

            if (name?.Any(char.IsControl) == true)
                throw new InvalidDataException("Remove control characters from SYNCCLIPBOARD_USERNAME.");

            displayName = name ?? RandomNumberGenerator.GetString(Alphabet, 12);
            if (password is null)
                generatedPassword = RandomNumberGenerator.GetString(Alphabet, 24);

            return (displayName, password ?? generatedPassword);
        });

        // Only the creator reaches this point with a generated value, after the atomic save.
        if (displayName is not null)
        {
            output ??= Console.Out;
            output.WriteLine($"Initial username: {displayName}");
            if (generatedPassword is not null)
                output.WriteLine($"Initial password: {generatedPassword}");
        }

        if (importedPassword is not null)
            RemoveImportedPassword(Path.Combine(directory, "appsettings.json"), importedPassword);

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A bind mount can reject replacement even when the file looks writable.
        }

        Console.Error.WriteLine("Credentials saved. Remove the legacy AppSettings password from the external configuration.");
    }

    private static void ReplacePassword(string path, byte[] json, Range range)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        try
        {
            using (var file = new FileStream(temporary, options))
            {
                file.Write(json.AsSpan(0, range.Start.Value));
                JsonSerializer.Serialize(file, MigratedPassword);
                file.Write(json.AsSpan(range.End.Value));
                file.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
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
