using Microsoft.Extensions.Caching.Memory;
using SyncClipboard.Shared.Utilities;
using System.Collections.Concurrent;
using System.Text.Json;

namespace SyncClipboard.Server.Core.Services;

public sealed class CurrentClipboardStore(ServerEnvProvider env, IMemoryCache cache)
{
    private const string FileName = "SyncClipboard.json";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    private async Task<ScopeGuard> LockAsync(string path, CancellationToken token)
    {
        var gate = _locks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        return new ScopeGuard(() => gate.Release());
    }

    // The directory key serializes history + clipboard changes. Reads only take the JSON file lock.
    internal Task<ScopeGuard> LockUpdateAsync(string userId, CancellationToken token) =>
        LockAsync(env.GetUserDir(userId), token);

    // No request or retention job may still hold this account when it is purged.
    internal void Forget(string userId)
    {
        var directory = env.GetUserDir(userId);
        var path = Path.Combine(directory, FileName);
        cache.Remove(path);
        _locks.TryRemove(path, out _);
        _locks.TryRemove(directory, out _);
    }

    public async Task<ProfileDto> ReadAsync(string userId, CancellationToken token)
    {
        var path = Path.Combine(env.GetUserDir(userId), FileName);
        using var guard = await LockAsync(path, token);
        if (cache.TryGetValue(path, out ProfileDto? cached) && cached is not null)
            return cached;

        ProfileDto? profile;
        try
        {
            var text = await File.ReadAllTextAsync(path, token);
            profile = JsonSerializer.Deserialize<ProfileDto>(text);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            profile = null;
        }

        profile ??= await new TextProfile(string.Empty).ToProfileDto(token);
        cache.Set(path, profile, CacheLifetime);
        return profile;
    }

    public async Task SaveAsync(string userId, ProfileDto profile, CancellationToken token)
    {
        var directory = env.GetUserDir(userId);
        var path = Path.Combine(directory, FileName);
        using var guard = await LockAsync(path, token);
        Directory.CreateDirectory(directory);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            profile.SyncedAt = DateTimeOffset.Now;
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
                await JsonSerializer.SerializeAsync(stream, profile, cancellationToken: token);

            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            cache.Set(path, profile, CacheLifetime);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
