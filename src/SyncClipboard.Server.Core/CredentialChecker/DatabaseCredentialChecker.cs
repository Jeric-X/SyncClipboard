using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace SyncClipboard.Server.Core.CredentialChecker;

public sealed class DatabaseCredentialChecker : ICredentialChecker
{
    private sealed record Credentials(string UserName, string PasswordHash, bool PasswordChangeRequired);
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
    private readonly string _userId;
    private readonly Lock _gate = new();
    private volatile Session _session;

    internal DatabaseCredentialChecker(UserEntity owner)
    {
        if (!ValidName(owner.UserName) || !ValidHash(owner.PasswordHash))
            throw new InvalidDataException("Invalid server account. Repair or restore server.db.");

        _userId = owner.UserId;
        _session = new(new Credentials(owner.UserName, owner.PasswordHash, owner.PasswordChangeRequired));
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

    internal bool ChangePassword(ServerDbContext db, string? sessionId, string currentPassword, string newPassword)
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

            // A single SQLite statement commits both fields before the active session changes.
            var changed = db.Users
                .Where(user => user.UserId == _userId && user.PasswordHash == session.Credentials.PasswordHash)
                .ExecuteUpdate(setters => setters
                    .SetProperty(user => user.PasswordHash, updated.PasswordHash)
                    .SetProperty(user => user.PasswordChangeRequired, false));
            if (changed != 1)
                return false;

            _session = new(updated);
        }
        session.Revoked.Cancel();
        return true;
    }

    internal static string HashInitialPassword([NotNull] string? name, string? password)
    {
        if (!ValidName(name) || string.IsNullOrWhiteSpace(password))
            throw new InvalidDataException(
                "Check SYNCCLIPBOARD_USERNAME (non-blank, without ':') and SYNCCLIPBOARD_PASSWORD (non-blank).");

        return Hasher.HashPassword(name, password);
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
}
