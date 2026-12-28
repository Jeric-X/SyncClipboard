using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Services.History;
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
        public bool IsExpired(DateTimeOffset cutoff) => CompletedAt <= cutoff;

        public bool Matches(string name, string? expectedHash, DateTimeOffset cutoff) =>
            FileName == name && !IsExpired(cutoff)
            && (expectedHash is null || Utility.SHA256Same(TransferDataHash, expectedHash));
    }

    private sealed class UploadState
    {
        public HashSet<string> Active { get; } = [];
        public ConcurrentDictionary<string, byte> PendingDeletion { get; } = new();
    }

    private const string InfoFile = "info.json";
    private const string DataFolder = "data";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, UploadState> _states = new();

    private string Root(string userId) => Path.Combine(env.GetUserDir(userId), "uploads");

    internal UploadReservations Reservations { get; } = new();
    private readonly HashSet<string> _unmeasured = [];

    internal void Forget(string userId)
    {
        _states.TryRemove(Root(userId), out _);
        using var guard = Reservations.Enter();
        Reservations.Forget(userId);
        _unmeasured.Remove(userId);
    }

    // Run before serving requests. Retry failed scans under the reservation gate before admitting growth.
    internal void EnsureMeasured(string userId, bool instanceLimited, CancellationToken token)
    {
        if (_unmeasured.Count == 0)
            return;

        foreach (var id in _unmeasured.Where(id => instanceLimited || id == userId).ToArray())
        {
            RestoreUsage(id, token);
            if (_unmeasured.Contains(id))
                throw new HistoryQuotaException("storage_unavailable");
        }
    }

    internal void RestoreUsage(string userId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var measured = new List<(string Directory, long Bytes)>();
        try
        {
            var root = Root(userId);
            _states.TryGetValue(root, out var state);
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                if (state?.PendingDeletion.ContainsKey(directory) == true)
                    continue;

                var data = Path.Combine(directory, DataFolder);
                var bytes = HistoryDirectoryScanner.Measure(data, logger, token)
                    ?? throw new IOException("Pending upload usage is unavailable.");
                measured.Add((data, bytes));
            }
        }
        catch (DirectoryNotFoundException) when (!File.Exists(Root(userId))) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            _unmeasured.Add(userId);
            logger?.LogWarning("Cannot measure pending upload usage. {ExceptionType} HResult={HResult:X8}",
                ex.GetType().Name, ex.HResult);
            return;
        }

        Reservations.Forget(userId);
        foreach (var (directory, bytes) in measured)
            Reservations.Set(userId, directory, bytes);
        _unmeasured.Remove(userId);
    }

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
        var state = _states.GetOrAdd(root, static _ => new());
        var name = $"{Guid.NewGuid():N}.tmp";
        var temporary = Path.Combine(root, name);
        lock (state)
            state.Active.Add(temporary);

        return new TemporaryUpload(temporary, () =>
        {
            lock (state)
            {
                state.Active.Remove(temporary);
                if (Directory.Exists(temporary))
                    Discard(userId, temporary, state);
            }
        });
    }

    internal async Task UploadAsync(
        string userId, string name, Stream body, CancellationToken token, HistoryStorageUsage? usage = null)
    {
        using var upload = BeginUpload(userId);
        var path = upload.CreateDataPath(name);
        using var hash = SHA256.Create();
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
        await using (var writer = new CryptoStream(file, hash, CryptoStreamMode.Write))
            await HistoryStorageUsage.CopyAsync(usage, userId, path, body, writer, token);

        var info = new UploadInfo(name, Convert.ToHexString(hash.Hash!), _clock.GetUtcNow());
        var manifest = Path.Combine(upload.DirectoryPath, InfoFile);
        await File.WriteAllBytesAsync(manifest, JsonSerializer.SerializeToUtf8Bytes(info), token);
        var root = Root(userId);
        var id = Path.GetFileNameWithoutExtension(upload.DirectoryPath);
        lock (_states[root])
        {
            var completed = Path.Combine(root, id);
            var source = Path.Combine(upload.DirectoryPath, DataFolder);
            using var guard = Reservations.Enter();
            token.ThrowIfCancellationRequested();
            Directory.Move(upload.DirectoryPath, completed);
            Reservations.Set(userId, Path.Combine(completed, DataFolder), Reservations.Reserved(userId, source));
            Reservations.Set(userId, source, 0);
        }
    }

    internal sealed class Lease(FileHashInfo file, Action release) : IDisposable
    {
        internal FileHashInfo File => file;

        internal async Task<bool> VerifyAsync(CancellationToken token)
        {
            var actual = await Utility.CalculateFileSHA256(file.Path, token);
            return Utility.SHA256Same(actual, file.Hash);
        }

        public void Dispose() => release();
    }

    // A matched upload is consumed by this request, even if validation or the move fails.
    // Never choose between different legacy payloads.
    internal Lease? Acquire(string userId, string name, string? expectedHash, CancellationToken token)
    {
        var root = Root(userId);
        if (!Directory.Exists(root))
            return null;

        var state = _states.GetOrAdd(root, static _ => new());
        lock (state)
        {
            var (selected, contentHash) = FindAvailableUpload(root, name, expectedHash, state, token);
            if (selected is null)
                return null;

            state.Active.Add(selected);
            var path = Path.Combine(selected, DataFolder, name);
            return new Lease(new FileHashInfo(path, contentHash!), () =>
            {
                lock (state)
                {
                    state.Active.Remove(selected);
                    Discard(userId, selected, state);
                }
            });
        }
    }

    // WebDAV may upload an attachment before discovering that history already has the record.
    internal void DiscardDuplicate(string userId, string name, string hash, CancellationToken token)
    {
        try
        {
            Acquire(userId, name, hash, token)?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // History reuse does not require staging to be available. Expiry will retry cleanup.
            logger?.LogWarning("Cannot clean duplicate upload. {ExceptionType} HResult={HResult:X8}",
                ex.GetType().Name, ex.HResult);
        }
    }

    private (string? Directory, string? Hash) FindAvailableUpload(
        string root, string name, string? expectedHash, UploadState state, CancellationToken token)
    {
        string? selected = null;
        string? contentHash = null;
        var cutoff = _clock.GetUtcNow() - Lifetime;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            if (state.PendingDeletion.ContainsKey(directory))
                continue;

            var hash = GetMatchingHash(directory, name, expectedHash, cutoff);
            if (hash is null)
                continue;

            // Leased uploads still count towards ambiguity, even after finding an available copy.
            if (contentHash is not null && !Utility.SHA256Same(contentHash, hash))
                throw new InvalidOperationException("Multiple uploads match this name. Specify TransferDataHash.");

            contentHash = hash;
            if (!state.Active.Contains(directory))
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
        var state = _states.GetOrAdd(root, static _ => new());
        RetryPendingDeletions(state, token);

        if (!Directory.Exists(root))
            return;

        var cutoff = _clock.GetUtcNow() - Lifetime;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                token.ThrowIfCancellationRequested();
                lock (state)
                {
                    if (state.Active.Contains(directory) || state.PendingDeletion.ContainsKey(directory))
                        continue;

                    if (IsExpiredUpload(directory, cutoff))
                        Discard(userId, directory, state);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Cannot enumerate pending uploads under {Root}.", root);
        }
    }

    private void RetryPendingDeletions(UploadState state, CancellationToken token)
    {
        lock (state)
        {
            foreach (var directory in state.PendingDeletion.Keys)
            {
                token.ThrowIfCancellationRequested();
                DeleteDirectory(directory, state);
            }
        }
    }

    private bool IsExpiredUpload(string directory, DateTimeOffset cutoff)
    {
        // An interrupted upload has no completion time. Its writer is no longer active.
        if (directory.EndsWith(".tmp", StringComparison.Ordinal))
            return Guid.TryParseExact(Path.GetFileNameWithoutExtension(directory), "N", out _);

        return Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
            && TryReadInfo(directory, out var info) && (info is null || info.IsExpired(cutoff));
    }

    private void Discard(string userId, string directory, UploadState state)
    {
        // Failed startup scans may retry concurrently. Retire the upload and release it together.
        using (Reservations.Enter())
        {
            state.PendingDeletion.TryAdd(directory, 0);
            Reservations.Set(userId, Path.Combine(directory, DataFolder), 0);
        }
        DeleteDirectory(directory, state);
    }

    private void DeleteDirectory(string directory, UploadState state)
    {
        try
        {
            // Unpublish first so failed cleanup can be retried on the next sweep.
            var manifest = Path.Combine(directory, InfoFile);
            if (File.Exists(manifest))
                File.Delete(manifest);
            Directory.Delete(directory, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Cannot remove pending upload under {Directory}.", directory);
            return;
        }

        state.PendingDeletion.TryRemove(directory, out _);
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
