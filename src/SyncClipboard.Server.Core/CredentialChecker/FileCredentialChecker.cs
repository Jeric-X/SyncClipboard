using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Server.Core.CredentialChecker;

public sealed class FileCredentialChecker : ICredentialChecker
{
    private sealed record Credentials(string UserName, string PasswordHash, bool PasswordChangeRequired = false);
    private sealed class Session(Credentials credentials)
    {
        public Credentials Credentials { get; } = credentials;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Revoked { get; } = new();
    }

    private const int Iterations = 100_000;
    private static readonly PasswordHasher<string> Hasher = new(Options.Create(new PasswordHasherOptions
    {
        IterationCount = Iterations
    }));
    private static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false };
    private readonly string _path;
    private readonly Lock _gate = new();
    private volatile Session _session;

    private FileCredentialChecker(string path, Credentials credentials)
    {
        _path = path;
        _session = new(credentials);
    }

    public bool PasswordChangeRequired => _session.Credentials.PasswordChangeRequired;

    public bool Check(string name, string password) => Authenticate(name, password) is not null;

    internal string? Authenticate(string name, string password)
    {
        var session = _session;
        var credentials = session.Credentials;
        return name == credentials.UserName &&
            Hasher.VerifyHashedPassword(name, credentials.PasswordHash, password) != PasswordVerificationResult.Failed &&
            session == _session ? session.Id : null;
    }

    internal CancellationToken GetSessionRevocation(string? sessionId)
    {
        var session = _session;
        return session.Id == sessionId ? session.Revoked.Token : new CancellationToken(canceled: true);
    }

    internal bool ChangePassword(string? sessionId, string currentPassword, string newPassword)
    {
        var session = _session;
        var name = session.Credentials.UserName;
        if (sessionId != session.Id || !Check(name, currentPassword))
            return false;

        // Leave room for Base64 expansion and other headers in subsequent Basic requests.
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword == currentPassword ||
            Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(newPassword) > 16 * 1024)
            throw new ArgumentException("Choose a different, non-blank password that fits in the Basic header.");

        var updated = new Credentials(name, Hasher.HashPassword(name, newPassword), PasswordChangeRequired: false);
        lock (_gate)
        {
            if (_session != session)
                return false;

            using var writer = BeginWrite($"{_path}.init.tmp");
            if (Load(_path) != session.Credentials)
                throw new IOException("Stored credentials changed. Restart the server before retrying.");

            Save(_path, updated, overwrite: true);
            _session = new(updated);
        }
        session.Revoked.Cancel();
        return true;
    }

    public static FileCredentialChecker Open(string directory, string? initialUserName, string? initialPassword) =>
        Open(directory, () => (initialUserName, initialPassword));

    internal static FileCredentialChecker Open(string directory, Func<(string? UserName, string? Password)> initialize)
    {
        var path = Path.Combine(directory, "server-settings.json");
        if (Load(path) is { } existing)
            return new(path, existing);

        // Serialize first start across processes sharing a volume, before generating any secrets.
        using var creation = BeginWrite($"{path}.init.tmp");
        if (Load(path) is { } created)
            return new(path, created);

        var (initialUserName, initialPassword) = initialize();
        if (!ValidName(initialUserName) || string.IsNullOrWhiteSpace(initialPassword))
            throw new InvalidDataException(
                "Check SYNCCLIPBOARD_USERNAME (non-blank, without ':') and SYNCCLIPBOARD_PASSWORD (non-blank).");

        var initial = new Credentials(initialUserName, Hasher.HashPassword(initialUserName, initialPassword),
            PasswordChangeRequired: true);
        Save(path, initial, overwrite: false);
        return new(path, initial);
    }

    private static SafeFileHandle BeginWrite(string path)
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

    private static Credentials? Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var credentials = JsonSerializer.Deserialize<Credentials>(file, Json);
            if (credentials is null || !ValidName(credentials.UserName) || !ValidHash(credentials.PasswordHash))
                throw new InvalidDataException($"Repair or restore {path}. Expected a UserName and a valid PasswordHash.");

            return credentials;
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

    private static void Save(string path, Credentials credentials, bool overwrite)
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
            File.Move(temporary, path, overwrite);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
