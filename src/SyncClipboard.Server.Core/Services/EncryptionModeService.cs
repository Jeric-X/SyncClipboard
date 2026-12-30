using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Attributes;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Utilities;
using SyncClipboard.Shared.Utilities;
using System.Text.Json;

namespace SyncClipboard.Server.Core.Services;

// Await recovery before the cleanup workers and the HTTP listener start.
internal sealed class EncryptionModeRecovery(IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        var users = await db.Users.Where(u => u.State == UserState.Enabled || u.State == UserState.Disabled)
            .Select(u => u.UserId).ToListAsync(cancellationToken);
        var modes = scope.ServiceProvider.GetRequiredService<EncryptionModeService>();
        foreach (var userId in users)
            await modes.RecoverAsync(userId, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

// One gate per account, with the same lifetime as UserOperations. Only a mode change
// drains active requests. Normal uploads and downloads continue to run in parallel.
internal sealed class EncryptionGate
{
    private readonly SemaphoreSlim _admission = new(1);
    private readonly Lock _sync = new();
    private int _active;
    private TaskCompletionSource? _drained;

    public async Task<ScopeGuard> LockAsync(CancellationToken token)
    {
        await _admission.WaitAsync(token);
        return new ScopeGuard(() => _admission.Release());
    }

    public ScopeGuard Enter()
    {
        lock (_sync)
            _active++;
        return new ScopeGuard(() =>
        {
            lock (_sync)
            {
                if (--_active == 0)
                {
                    _drained?.TrySetResult();
                    _drained = null;
                }
            }
        });
    }

    public Task DrainAsync(CancellationToken token)
    {
        lock (_sync)
        {
            if (_active == 0)
                return Task.CompletedTask;
            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drained.Task.WaitAsync(token);
        }
    }
}

public sealed class EncryptionModeService(ServerEnvProvider env, HistoryService history,
    IHubContext<SyncClipboardHub, ISyncClipboardClient> hub, ILogger<EncryptionModeService> logger)
{
    private static EncryptionGate Gate(HttpContext http) => http.Features.GetRequiredFeature<EncryptionGate>();

    internal static async Task TrackSyncAsync(HttpContext http, RequestDelegate next)
    {
        var sync = http.GetEndpoint()?.Metadata.GetMetadata<SyncRequestAttribute>();
        if (sync is null)
        {
            await next(http);
            return;
        }

        var service = http.RequestServices.GetRequiredService<EncryptionModeService>();
        using var request = await service.EnterSyncAsync(http, sync.RequireMode);
        if (request is null)
        {
            http.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
            return;
        }
        await next(http);
    }

    private async Task<ScopeGuard?> EnterSyncAsync(HttpContext http, bool requireMode)
    {
        var gate = Gate(http);
        using var guard = await gate.LockAsync(http.RequestAborted);
        var mode = await LoadAsync(http);
        http.Response.Headers.CacheControl = "no-store";
        if (requireMode)
        {
            if (mode.Pending || mode.Enabled && !EncryptionMode.IsValidCheck(mode.Check))
                return null;

            var header = http.Request.Headers[EncryptionMode.EncryptedHeader];
            if (mode.Enabled ? header.Count != 1 || header[0] != mode.Salt : header.Count != 0)
                return null;
        }
        history.Mode = mode;
        return gate.Enter();
    }

    internal async Task<EncryptionMode?> GetForSettingsAsync(HttpContext http)
    {
        using var guard = await Gate(http).LockAsync(http.RequestAborted);
        return await LoadForSettingsAsync(http);
    }

    // Only the signed-in settings page can reset malformed data. A missing file
    // still means plain mode. I/O and permission errors propagate.
    private async Task<EncryptionMode?> LoadForSettingsAsync(HttpContext http)
    {
        try
        {
            var mode = await LoadAsync(http);
            return mode.Check is null || EncryptionMode.IsValidCheck(mode.Check) ? mode : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return null;
        }
    }

    internal async Task<EncryptionMode?> SetCheckAsync(HttpContext http, string check, string salt)
    {
        using var guard = await Gate(http).LockAsync(http.RequestAborted);
        var current = await LoadAsync(http);
        if (current.Pending || !current.Enabled || current.Check is not null)
            return null;

        var mode = current with { Check = check, Salt = salt };
        await PublishAsync(http.User.GetUserId(), mode, http.RequestAborted);
        return mode;
    }

    // A reset has no requested switch position. Preserve the interrupted target if known.
    internal async Task<EncryptionMode?> ChangeAsync(HttpContext http, bool? enabled)
    {
        var gate = Gate(http);
        using var guard = await gate.LockAsync(http.RequestAborted);
        var userId = http.User.GetUserId();
        var current = await LoadForSettingsAsync(http);
        if (enabled.HasValue)
        {
            if (current is null || current.Pending || enabled == current.Enabled)
                return null;
        }
        else if (current is { Pending: false, Check: null })
            return null;

        await gate.DrainAsync(http.RequestAborted);
        var mode = new EncryptionMode(enabled ?? current?.Enabled ?? true, Pending: true);
        // Once this marker is committed, interrupted cleanup must finish before any
        // request can use the new mode, even after a process restart.
        await SaveAsync(userId, mode, http.RequestAborted);
        return await FinishSwitchAsync(userId, mode);
    }

    internal async Task RecoverAsync(string userId, CancellationToken token)
    {
        try
        {
            var mode = await ReadStoredAsync(env, userId, token);
            if (mode.Pending)
                await FinishSwitchAsync(userId, mode);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // The affected account stays blocked. Other accounts can still start.
            logger.LogError(ex, "Could not recover encryption settings for {UserId}.", userId);
        }
    }

    private async Task<EncryptionMode> FinishSwitchAsync(string userId, EncryptionMode pending)
    {
        await history.ResetForModeChangeAsync(userId);
        var mode = pending with { Pending = false };
        await PublishAsync(userId, mode, CancellationToken.None);
        return mode;
    }

    private async Task PublishAsync(string userId, EncryptionMode mode, CancellationToken token)
    {
        await SaveAsync(userId, mode, token);
        try
        {
            await hub.Clients.User(userId).EncryptionChanged();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not notify clients of encryption change for {UserId}.", userId);
        }
    }

    private Task<EncryptionMode> LoadAsync(HttpContext http) =>
        ReadStoredAsync(env, http.User.GetUserId(), http.RequestAborted);

    internal static async Task<EncryptionMode> ReadStoredAsync(IProfileEnv env, string userId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(env.GetUserDir(userId), "encryption.json");
        // FileInfo.Attributes reports a missing path without throwing. File.Exists also hides access errors.
        if (new FileInfo(path).Attributes == (FileAttributes)(-1))
            return new EncryptionMode();

        var json = await File.ReadAllTextAsync(path, token);
        var mode = JsonSerializer.Deserialize<EncryptionMode>(json);
        if (mode == null || !mode.HasValidParameters())
            throw new InvalidDataException("Invalid encryption settings.");

        return mode;
    }

    private async Task SaveAsync(string userId, EncryptionMode mode, CancellationToken token)
    {
        var directory = env.GetUserDir(userId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "encryption.json");
        var temporary = path + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await JsonSerializer.SerializeAsync(stream, mode, cancellationToken: token);

            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
