using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Models;
using SyncClipboard.Shared.Utilities;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace SyncClipboard.Server.Core.Services;

public sealed class PendingUploadStore(
    ServerEnvProvider env, TimeProvider? clock = null, ILogger<PendingUploadStore>? logger = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, HashSet<string>> _active = new();

    private string Root(string userId) => Path.Combine(env.GetUserDir(userId), "uploads");

    internal void EnsureFolder(string userId) => Directory.CreateDirectory(Root(userId));

    // Use an exact, filesystem-independent name key. Keep the original leaf name for profile validation.
    private static string NameKey(string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    internal async Task UploadAsync(string userId, string name, Stream body, CancellationToken token)
    {
        var root = Root(userId);
        var active = _active.GetOrAdd(root, static _ => []);
        var id = Guid.NewGuid().ToString("N");
        var temporary = Path.Combine(root, $"{id}.tmp");
        lock (active)
            active.Add(temporary);

        try
        {
            Directory.CreateDirectory(temporary);
            var path = Path.Combine(temporary, name);
            using var hash = SHA256.Create();
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            await using (var writer = new CryptoStream(file, hash, CryptoStreamMode.Write))
                await body.CopyToAsync(writer, token);

            // Extraction and failed retries can change directory timestamps. Persist the completion time in the name.
            var completed = _clock.GetUtcNow().UtcTicks;
            var ready = Path.Combine(root, $"{NameKey(name)}.{Convert.ToHexString(hash.Hash!)}.{completed}.{id}");
            lock (active)
            {
                token.ThrowIfCancellationRequested();
                Directory.Move(temporary, ready);
            }
        }
        finally
        {
            lock (active)
            {
                active.Remove(temporary);
                if (Directory.Exists(temporary))
                    DeleteDirectory(temporary);
            }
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

        var prefix = NameKey(name) + ".";
        var active = _active.GetOrAdd(root, static _ => []);
        lock (active)
        {
            string? selected = null;
            string? contentHash = null;
            var cutoff = (_clock.GetUtcNow() - Lifetime).UtcTicks;
            foreach (var directory in Directory.EnumerateDirectories(root, prefix + "*"))
            {
                token.ThrowIfCancellationRequested();
                if (!TryReadUpload(directory, out var hash, out var completed) || completed <= cutoff
                    || (expectedHash is not null && !Utility.SHA256Same(hash, expectedHash))
                    || !File.Exists(Path.Combine(directory, name)))
                    continue;

                if (contentHash is not null && contentHash != hash)
                    throw new InvalidOperationException("Multiple uploads match this name. Specify TransferDataHash.");

                contentHash = hash;
                if (!active.Contains(directory))
                    selected ??= directory;
            }

            if (selected is null)
                return null;

            active.Add(selected);
            return new Lease(new FileHashInfo(Path.Combine(selected, name), contentHash!), () =>
            {
                lock (active)
                {
                    active.Remove(selected);
                    if (!File.Exists(Path.Combine(selected, name)))
                        DeleteDirectory(selected);
                }
            });
        }
    }

    private static bool TryReadUpload(string directory, out string hash, out long completed)
    {
        var parts = Path.GetFileName(directory).Split('.');
        hash = string.Empty;
        completed = 0;
        if (parts.Length != 4 || !Utility.IsValidSHA256(parts[0]) || !Utility.IsValidSHA256(parts[1])
            || !long.TryParse(parts[2], out completed) || !Guid.TryParseExact(parts[3], "N", out _))
            return false;

        hash = parts[1];
        return true;
    }

    // Clients may issue DELETE /file before each upload, including between another client's two PUTs.
    internal void CleanExpired(string userId, CancellationToken token)
    {
        var root = Root(userId);
        if (!Directory.Exists(root))
            return;

        var active = _active.GetOrAdd(root, static _ => []);
        var cutoff = (_clock.GetUtcNow() - Lifetime).UtcTicks;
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
                    if (interrupted || (TryReadUpload(directory, out _, out var completed) && completed <= cutoff))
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
    IServiceScopeFactory scopes, PendingUploadStore uploads, ILogger<PendingUploadCleaner> logger) : BackgroundService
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
                    stoppingToken.ThrowIfCancellationRequested();
                    try
                    {
                        uploads.CleanExpired(userId, stoppingToken);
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
