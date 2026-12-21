using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace SyncClipboard.Server.Core.CredentialChecker;

public sealed class FileCredentialChecker : ICredentialChecker
{
    private sealed record Credentials(string UserName, string PasswordHash, bool PasswordChangeRequired = false);

    private const int Iterations = 100_000;
    private static readonly PasswordHasher<string> Hasher = new(Options.Create(new PasswordHasherOptions
    {
        IterationCount = Iterations
    }));
    private static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false };
    private readonly Credentials _credentials;

    private FileCredentialChecker(Credentials credentials) => _credentials = credentials;

    public bool PasswordChangeRequired => _credentials.PasswordChangeRequired;

    public bool Check(string name, string password) =>
        name == _credentials.UserName &&
        Hasher.VerifyHashedPassword(name, _credentials.PasswordHash, password) != PasswordVerificationResult.Failed;

    public static FileCredentialChecker Open(string directory, string? initialUserName, string? initialPassword) =>
        Open(directory, () => (initialUserName, initialPassword));

    internal static FileCredentialChecker Open(string directory, Func<(string? UserName, string? Password)> initialize)
    {
        var path = Path.Combine(directory, "server-settings.json");
        if (Load(path) is { } existing)
            return existing;

        // Serialize first start across processes sharing a volume, before generating any secrets.
        using var creation = BeginCreation($"{path}.init.tmp");
        if (Load(path) is { } created)
            return created;

        var (initialUserName, initialPassword) = initialize();
        if (!ValidName(initialUserName) || string.IsNullOrWhiteSpace(initialPassword))
            throw new InvalidDataException(
                "Check SYNCCLIPBOARD_USERNAME (non-blank, without ':') and SYNCCLIPBOARD_PASSWORD (non-blank).");

        var initial = new Credentials(initialUserName, Hasher.HashPassword(initialUserName, initialPassword),
            PasswordChangeRequired: true);
        SaveNew(path, initial);
        return new(initial);
    }

    private static SafeFileHandle BeginCreation(string path)
    {
        try
        {
            return File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when (File.Exists(path))
        {
            throw new IOException(
                $"Credential setup in progress. Retry later. If interrupted, stop all instances and remove {path}.", ex);
        }
    }

    private static FileCredentialChecker? Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var credentials = JsonSerializer.Deserialize<Credentials>(file, Json);
            if (credentials is null || !ValidName(credentials.UserName) || !ValidHash(credentials.PasswordHash))
                throw new InvalidDataException($"Repair or restore {path}. Expected a UserName and a valid PasswordHash.");

            return new(credentials);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Repair or restore {path}. Invalid credentials file.", ex);
        }
        catch (FileNotFoundException) when (new FileInfo(path).LinkTarget is null)
        {
            return null;
        }
    }

    private static bool ValidName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Contains(':');

    private static bool ValidHash(string? hash)
    {
        // Identity V3 stores a 13-byte header followed by a 16-byte salt and 32-byte subkey.
        Span<byte> bytes = stackalloc byte[13 + 16 + 32];
        return Convert.TryFromBase64String(hash ?? "", bytes, out var length) && length == bytes.Length
            && bytes[0] == 1
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[1..]) == (uint)KeyDerivationPrf.HMACSHA512
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[5..]) == Iterations
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[9..]) == 16;
    }

    private static void SaveNew(string path, Credentials credentials)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, credentials);
                stream.Flush(true);
            }
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
