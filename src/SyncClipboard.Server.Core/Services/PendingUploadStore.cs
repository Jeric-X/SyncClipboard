using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Services.User;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Models;
using SyncClipboard.Shared.Utilities;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace SyncClipboard.Server.Core.Services;

public sealed class PendingUploadStore(
    IProfileEnv env, TimeProvider? clock = null, ILogger<PendingUploadStore>? logger = null)
{
    private sealed record UploadInfo(string FileName, string TransferDataHash, DateTimeOffset CompletedAt)
    {
        public bool Matches(string name, string? expectedHash, DateTimeOffset cutoff) =>
            FileName == name && CompletedAt > cutoff
            && (expectedHash is null || Utility.SHA256Same(TransferDataHash, expectedHash));
    }

    private const string InfoFile = "info.json";
    private const string DataFolder = "data";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, HashSet<string>> _active = new();

    private string Root(string userId) => Path.Combine(env.GetUserDir(userId), "uploads");

    internal void Forget(string userId) => _active.TryRemove(Root(userId), out _);

    internal void EnsureFolder(string userId) => Directory.CreateDirectory(Root(userId));

    // Both upload routes write into a private directory. Only the two-request route
    // publishes a manifest and makes the upload discoverable by name.
    internal sealed class TemporaryUpload(string directory, Action release) : IDisposable
    {
        public string DirectoryPath => directory;

        internal string CreateDataPath(string name)
        {
            var data = Directory.CreateDirectory(Path.Combine(directory, DataFolder));
            return Path.Combine(data.FullName, name);
        }

        public void Dispose() => release();
    }

    internal TemporaryUpload BeginUpload(string userId)
    {
        var root = Root(userId);
        var active = _active.GetOrAdd(root, static _ => []);
        var name = $"{Guid.NewGuid():N}.tmp";
        var temporary = Path.Combine(root, name);
        lock (active)
            active.Add(temporary);

        return new TemporaryUpload(temporary, () =>
        {
            lock (active)
            {
                active.Remove(temporary);
                if (Directory.Exists(temporary))
                    DeleteDirectory(temporary);
            }
        });
    }

    internal async Task UploadAsync(string userId, string name, Stream body, CancellationToken token)
    {
        using var upload = BeginUpload(userId);
        var path = upload.CreateDataPath(name);
        using var hash = SHA256.Create();
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        await using (var writer = new CryptoStream(file, hash, CryptoStreamMode.Write))
            await body.CopyToAsync(writer, token);

        var info = new UploadInfo(name, Convert.ToHexString(hash.Hash!), _clock.GetUtcNow());
        var manifest = Path.Combine(upload.DirectoryPath, InfoFile);
        await File.WriteAllBytesAsync(manifest, JsonSerializer.SerializeToUtf8Bytes(info), token);
        var root = Root(userId);
        var id = Path.GetFileNameWithoutExtension(upload.DirectoryPath);
        lock (_active[root])
        {
            token.ThrowIfCancellationRequested();
            Directory.Move(upload.DirectoryPath, Path.Combine(root, id));
        }
    }

    internal sealed class Lease(FileHashInfo file, Action release) : IDisposable
    {
        internal FileHashInfo File => file;

        internal async Task<bool> VerifyAsync(CancellationToken token)
        {
            var actual = await Utility.CalculateFileSHA256(file.Path, token);
            if (Utility.SHA256Same(actual, file.Hash))
                return true;

            System.IO.File.Delete(file.Path);
            return false;
        }

        public void Dispose() => release();
    }

    // Reserve one complete upload through validation and the move into history. A profile mismatch
    // leaves intact bytes available for retry. Never choose between different legacy payloads.
    internal Lease? Acquire(string userId, string name, string? expectedHash, CancellationToken token)
    {
        var root = Root(userId);
        if (!Directory.Exists(root))
            return null;

        var active = _active.GetOrAdd(root, static _ => []);
        lock (active)
        {
            var (selected, contentHash) = FindAvailableUpload(root, name, expectedHash, active, token);
            if (selected is null)
                return null;

            active.Add(selected);
            var path = Path.Combine(selected, DataFolder, name);
            return new Lease(new FileHashInfo(path, contentHash!), () =>
            {
                lock (active)
                {
                    active.Remove(selected);
                    if (!File.Exists(path))
                        DeleteDirectory(selected);
                }
            });
        }
    }

    private (string? Directory, string? Hash) FindAvailableUpload(
        string root, string name, string? expectedHash, HashSet<string> active, CancellationToken token)
    {
        string? selected = null;
        string? contentHash = null;
        var cutoff = _clock.GetUtcNow() - Lifetime;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            var hash = GetMatchingHash(directory, name, expectedHash, cutoff);
            if (hash is null)
                continue;

            // Leased uploads still count towards ambiguity, even after finding an available copy.
            if (contentHash is not null && !Utility.SHA256Same(contentHash, hash))
                throw new InvalidOperationException("Multiple uploads match this name. Specify TransferDataHash.");

            contentHash = hash;
            if (!active.Contains(directory))
                selected ??= directory;
        }

        return (selected, contentHash);
    }

    private string? GetMatchingHash(string directory, string name, string? expectedHash, DateTimeOffset cutoff)
    {
        if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
            || !File.Exists(Path.Combine(directory, DataFolder, name)))
            return null;

        if (!TryReadInfo(directory, out var info) && expectedHash is null)
            throw new InvalidOperationException("Cannot confirm the contents of all matching uploads.");

        return info is not null && info.Matches(name, expectedHash, cutoff) ? info.TransferDataHash : null;
    }

    // A missing or corrupt manifest invalidates this upload. A transient read error must not delete it.
    private bool TryReadInfo(string directory, out UploadInfo? info)
    {
        info = null;
        try
        {
            using var stream = File.OpenRead(Path.Combine(directory, InfoFile));
            var stored = JsonSerializer.Deserialize<UploadInfo>(stream);
            if (!string.IsNullOrEmpty(stored?.FileName) && Utility.IsValidSHA256(stored.TransferDataHash)
                && stored.CompletedAt != default)
                info = stored;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Cannot read pending upload metadata under {Directory}.", directory);
            return false;
        }
    }

    // Clients may issue DELETE /file before each upload, including between another client's two PUTs.
    internal void CleanExpired(string userId, CancellationToken token)
    {
        var root = Root(userId);
        if (!Directory.Exists(root))
            return;

        var active = _active.GetOrAdd(root, static _ => []);
        var cutoff = _clock.GetUtcNow() - Lifetime;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                token.ThrowIfCancellationRequested();
                lock (active)
                {
                    if (active.Contains(directory))
                        continue;

                    // An interrupted upload has no completion time. Its writer is no longer active.
                    var interrupted = directory.EndsWith(".tmp", StringComparison.Ordinal)
                        && Guid.TryParseExact(Path.GetFileNameWithoutExtension(directory), "N", out _);
                    if (interrupted || (Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
                        && TryReadInfo(directory, out var info) && (info is null || info.CompletedAt <= cutoff)))
                        DeleteDirectory(directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Cannot enumerate pending uploads under {Root}.", root);
        }
    }

    private void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Cannot remove pending upload under {Directory}.", directory);
        }
    }
}

internal sealed class PendingUploadCleaner(
    IServiceScopeFactory scopes, PendingUploadStore uploads,
    ILogger<PendingUploadCleaner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
                var users = await db.Users.Select(user => user.UserId).ToListAsync(stoppingToken);
                foreach (var userId in users)
                {
                    try
                    {
                        await UserOperations.RunBackgroundAsync(scope.ServiceProvider, userId, token =>
                        {
                            uploads.CleanExpired(userId, token);
                            return Task.CompletedTask;
                        }, stoppingToken);
                    }
                    catch (InvalidDataException ex)
                    {
                        logger.LogWarning(ex, "Skipping pending uploads for an invalid user ID.");
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Cannot clean expired uploads.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
