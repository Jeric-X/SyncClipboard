using SyncClipboard.Server.Core.CredentialChecker;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Server.Core.Utilities;

internal sealed class InitialCredentials
{
    // Old Basic authentication splits on every colon, and a null password falls back to "admin".
    private const string MigratedPassword = ":migrated:";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";

    private string? _importedPassword;
    private string? _displayName;
    private string? _generatedPassword;

    internal static string GenerateUserName() => RandomNumberGenerator.GetString(Alphabet, 12);
    internal static string GeneratePassword() => RandomNumberGenerator.GetString(Alphabet, 24);

    public (string UserName, string Password, bool AllowSync) Read(IConfiguration configuration,
        Func<string, string?> getEnvironment, bool migratedHistory)
    {
        var name = getEnvironment("SYNCCLIPBOARD_USERNAME");
        var password = getEnvironment("SYNCCLIPBOARD_PASSWORD");
        // Both releases accept a complete pair. Only a legacy database migration distinguishes an upgrade.
        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(password))
            return migratedHistory ? (name, password, true) : NewInstallation(name, password);

        var settings = configuration.GetSection("AppSettings");
        if (settings.GetChildren().Any(section => section.Key.Equals("UserName", StringComparison.OrdinalIgnoreCase)
            || section.Key.Equals("Password", StringComparison.OrdinalIgnoreCase)))
        {
            _importedPassword = settings["Password"];
            if (string.IsNullOrWhiteSpace(_importedPassword) || _importedPassword == MigratedPassword)
                throw new InvalidDataException("Supply the original server credentials.");

            return (settings["UserName"] ?? "admin", _importedPassword, true);
        }

        return NewInstallation(name, password);
    }

    private (string UserName, string Password, bool AllowSync) NewInstallation(string? name, string? password)
    {
        // Match the WebUI's single-line inputs without trimming spaces from credentials.
        name = name?.Replace("\r", "").Replace("\n", "");
        password = password?.Replace("\r", "").Replace("\n", "");

        // A name that consumes the entire Basic credential budget would prevent the mandatory password change.
        if (name is not null && !DatabaseCredentialChecker.HasRoomForPassword(name))
        {
            name = null;
            password = null;
        }
        else if (name is not null && password is not null)
        {
            return (name, password, false);
        }

        if (name?.Any(char.IsControl) == true)
            throw new InvalidDataException("Remove control characters from SYNCCLIPBOARD_USERNAME.");

        _displayName = name ?? GenerateUserName();
        if (password is not null)
            return (_displayName, password, false);

        _generatedPassword = GeneratePassword();
        return (_displayName, _generatedPassword, false);
    }

    public void AfterSave(string directory, TextWriter? output)
    {
        if (_displayName is not null)
        {
            output ??= Console.Out;
            output.WriteLine($"Initial username: {_displayName}");
            if (_generatedPassword is not null)
                output.WriteLine($"Initial password: {_generatedPassword}");
        }

        if (_importedPassword is not null)
            RemoveImportedPassword(Path.Combine(directory, "appsettings.json"), _importedPassword);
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
