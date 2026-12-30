using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter;
using System.Security.Cryptography;

namespace SyncClipboard.Core.RemoteServer;

// Remote operations share the lifetime of their server. Only mode I/O needs to be serialized.
// Neither a confirmation dialog nor a system credential prompt holds the gate.
internal sealed class ServerEncryption(IEncryptionTarget target, EncryptionManager manager)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _active;

    internal event Action? SyncChanged;
    internal EncryptionState State => manager.State;

    internal void Activate(AccountConfig? account)
    {
        lock (manager.Sync)
        {
            _active = true;
            manager.Select(account, target.RequireEndToEndEncryption, target.IsStorage);
        }
    }

    internal void Deactivate()
    {
        lock (manager.Sync)
            _active = false;
    }

    private void EnsureActive()
    {
        if (!_active)
            throw new OperationCanceledException("Server is no longer active.");
    }

    private async Task<ScopeGuard> EnterAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        return new ScopeGuard(() => _gate.Release());
    }

    internal async Task RefreshAsync()
    {
        try
        {
            await InspectAsync(refresh: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_active) { }
        catch (Exception ex)
        {
            // Background refreshes publish their failure through the same state as manual refreshes.
            AppCore.TryGetCurrent()?.Logger.Write($"Encryption refresh failed: {ex.GetType().Name}");
        }
    }

    private async Task<EncryptionMode> InspectAsync(bool refresh,
        Func<CancellationToken, Task<EncryptionMode>>? readMode = null, CancellationToken token = default)
    {
        EncryptionMode mode;
        Task pending;
        bool changed;
        using (await EnterAsync(token).ConfigureAwait(false))
        {
            try
            {
                EnsureActive();
                if (refresh)
                    target.ClearModeCache();
                mode = await (readMode ?? target.ReadModeAsync)(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (mode.Pending || !mode.HasValidParameters())
                    throw new InvalidDataException("Invalid encryption mode.");
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                ReportFailure(ex);
                throw;
            }
            lock (manager.Sync)
            {
                EnsureActive();
                changed = State.Mode != null && State.Mode != mode;
                pending = manager.Observe(mode, target.RequireEndToEndEncryption);
            }
        }

        await pending.WaitAsync(token).ConfigureAwait(false);
        if (changed && _active)
            SyncChanged?.Invoke();
        return mode;
    }

    private void ReportFailure(Exception error)
    {
        lock (manager.Sync)
        {
            if (_active)
                manager.ReportFailure(error);
        }
    }

    internal async Task<WorkspaceCipher?> GetCipherAsync(CancellationToken token,
        Func<CancellationToken, Task<EncryptionMode>>? readMode = null)
    {
        var previous = State.Mode;
        var mode = await InspectAsync(false, readMode, token).ConfigureAwait(false);
        lock (manager.Sync)
        {
            EnsureActive();
            if (previous != null && previous != mode)
                throw new OperationCanceledException("Encryption settings changed.");
            return manager.GetCipher(mode);
        }
    }

    internal Task<EncryptionChangeResult> ClearStorageEncryptionAsync(Func<Task<bool>> confirm) =>
        ChangeStorageAsync(confirm, null, false);

    internal Task<EncryptionChangeResult> ResetStorageEncryptionAsync(string password, bool remember, Func<Task<bool>> confirm) =>
        ChangeStorageAsync(confirm, password, remember);

    private async Task<EncryptionChangeResult> ChangeStorageAsync(Func<Task<bool>> confirm, string? password, bool remember)
    {
        var state = State;
        if (!_active || target is not IEncryptedStorageAdapter storage ||
            !(password == null ? state.CanClearStorage : state.CanResetStorage))
            return EncryptionChangeResult.Changed;

        try
        {
            // Pin the exact remote version before asking the user, including for malformed JSON.
            var (json, version) = await storage.ReadStateJsonAsync(CancellationToken.None);
            if (json == null || !_active)
                return EncryptionChangeResult.Changed;
            if (IEncryptedStorageAdapter.StrongETag(version) is not { } tag)
                return EncryptionChangeResult.MissingVersion;
            if (!await confirm())
                return EncryptionChangeResult.Cancelled;
            if (!_active)
                return EncryptionChangeResult.Changed;
            if (password != null)
                return await ApplyPasswordAsync(password, remember, null, tag.Tag).ConfigureAwait(false);

            using (await EnterAsync().ConfigureAwait(false))
            {
                EnsureActive();
                if (!await storage.DeleteStateAsync(tag.Tag, CancellationToken.None).ConfigureAwait(false))
                    return EncryptionChangeResult.Changed;
            }
            await RefreshAsync().ConfigureAwait(false);
            return EncryptionChangeResult.Applied;
        }
        // A failed clear is shown in the mismatch banner. Keep that banner visible for retry.
        catch (Exception ex) when (password != null && ex is HttpRequestException or Amazon.Runtime.AmazonServiceException
            or Amazon.Runtime.AmazonClientException or TimeoutException or TaskCanceledException)
        {
            ReportFailure(ex);
            throw;
        }
    }

    internal async Task<EncryptionChangeResult> UnlockAsync(string password, bool remember)
    {
        var settingUp = State.Status == EncryptionStatus.Setup;
        var mode = await InspectAsync(refresh: true).ConfigureAwait(false);
        // An unlock attempt must never create a new server password after a reset.
        if (State.Status != (settingUp ? EncryptionStatus.Setup : EncryptionStatus.Locked))
            throw new InvalidOperationException("Encryption settings changed.");

        var result = await ApplyPasswordAsync(password, remember, settingUp ? null : mode).ConfigureAwait(false);
        if (result == EncryptionChangeResult.Changed)
            await RefreshAsync().ConfigureAwait(false);
        return result;
    }

    private async Task<EncryptionChangeResult> ApplyPasswordAsync(string password, bool remember,
        EncryptionMode? existing, string? resetVersion = null)
    {
        if (string.IsNullOrWhiteSpace(password) || existing == null && password.Length < EncryptionManager.MinimumPasswordLength)
            throw new ArgumentException("Invalid encryption password.");
        var mode = existing ?? new EncryptionMode(true, Salt: Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
        var bytes = await Task.Run(() => WorkspaceCipher.DeriveRoot(password, mode)).ConfigureAwait(false);
        try
        {
            Task pending;
            using (await EnterAsync().ConfigureAwait(false))
            {
                EnsureActive();
                if (existing == null)
                {
                    using var first = new WorkspaceCipher(mode, bytes);
                    mode = mode with { Check = first.CreateCheck() };
                    var result = resetVersion == null
                        ? await target.InitializeModeAsync(mode, CancellationToken.None).ConfigureAwait(false)
                        : await ((IEncryptedStorageAdapter)target).WriteModeAsync(mode, CancellationToken.None, resetVersion)
                            .ConfigureAwait(false);
                    if (result != EncryptionChangeResult.Applied)
                        return result;
                }
                lock (manager.Sync)
                {
                    EnsureActive();
                    pending = manager.UseKey(mode, bytes, remember);
                }
            }
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new LocalKeyException(remember, ex);
            }
            finally
            {
                if (_active)
                    SyncChanged?.Invoke();
            }
            return EncryptionChangeResult.Applied;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
