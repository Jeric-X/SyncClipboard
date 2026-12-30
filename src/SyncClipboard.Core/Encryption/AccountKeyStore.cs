using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;
using System.Security.Cryptography;
using System.Text.Json;

namespace SyncClipboard.Core.Encryption;

// Keep only the selected UUID in memory. OS requests may outlive that selection.
internal sealed class AccountKeyStore(ConfigBase config, IDesktopKeyStore vault)
{
    internal readonly Lock Sync = new();
    private readonly Dictionary<Guid, Task> _pending = [];
    private readonly HashSet<Guid> _disabled = [];
    private AccountConfig? _account;
    private EncryptionMode? _mode;
    internal AccountKey? Key { get; private set; }
    internal WorkspaceCipher? Cipher { get; private set; }
    internal bool IsPending => Key != null && _pending.ContainsKey(Key.Id);
    internal bool CanRead => Key is { Stored: true, AutoRead: true } && !_disabled.Contains(Key.Id);
    internal event Action? Changed;

    internal bool Select(AccountConfig? account)
    {
        var key = account == null ? null : AccountKey.Read(config, account);
        bool same = key != null && key.Id == Key?.Id && account == _account;
        if (!same)
            ClearCipher();
        _account = account;
        Key = key;
        return same;
    }

    internal void ClearCipher()
    {
        Cipher?.Dispose();
        Cipher = null;
        _mode = null;
    }

    // Called under Sync. Never hold it across a system authorization prompt.
    internal Task Restore(EncryptionMode? mode)
    {
        if (_mode != mode)
        {
            ClearCipher();
            _mode = mode;
        }
        if (_account is not { } account || Key is not { } key)
            return Task.CompletedTask;

        var pending = _pending.GetValueOrDefault(key.Id);
        if (mode == null || Cipher != null || !CanRead)
            return pending ?? Task.CompletedTask;
        if (mode.Check != null)
            return pending ?? Start(key, () => ReadAsync(account, key, mode));

        // A server reset invalidates the saved key, even during an earlier prompt.
        Disable(account, key);
        return pending ?? Start(key, () => DeleteAsync(account, key));
    }

    internal Task Install(EncryptionMode mode, byte[] bytes, bool remember)
    {
        var cipher = WorkspaceCipher.Verify(mode, bytes);
        ClearCipher();
        Cipher = cipher;
        _mode = mode;
        if (remember)
        {
            if (_account is not { } account || Key is not { } key)
                return Task.FromException(new InvalidDataException("Missing account key identifier."));
            return Start(key, () => SaveAsync(account, key, bytes, cipher));
        }
        if (_account is { } owner && Key is { Stored: true } saved)
        {
            return Start(saved, () =>
            {
                if (CanRead)
                    Disable(owner, saved);
                return DeleteAsync(owner, saved);
            });
        }
        return Task.CompletedTask;
    }

    internal Task ForgetAsync()
    {
        lock (Sync)
        {
            if (_account is { } account && Key is { Stored: true } key)
                return Start(key, () => DeleteAsync(account, key, forget: true));
            ClearCipher();
            Changed?.Invoke();
            return Task.CompletedTask;
        }
    }

    internal async Task RemoveAsync(AccountConfig account, Guid id)
    {
        while (true)
        {
            Task pending;
            lock (Sync)
            {
                if (AccountKey.Read(config, account) is not { } key || key.Id != id)
                    throw new OperationCanceledException("The account has changed.");
                if (_pending.TryGetValue(id, out var active))
                    pending = active;
                else if (key.Stored)
                    pending = Start(key, () => DeleteAsync(account, key, forget: true));
                else
                    return;
            }
            await pending.ConfigureAwait(false);
        }
    }

    private Task Start(AccountKey key, Func<Task> operation)
    {
        if (_pending.ContainsKey(key.Id))
            throw new InvalidOperationException("A key operation is already in progress.");
        var task = RunAsync();
        if (!task.IsCompleted)
        {
            _pending.Add(key.Id, task);
            Changed?.Invoke();
        }
        return task;

        async Task RunAsync()
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            finally
            {
                lock (Sync)
                {
                    _pending.Remove(key.Id);
                    if (Key?.Id == key.Id && _account != null)
                    {
                        Key = AccountKey.Read(config, _account);
                        Changed?.Invoke();
                    }
                }
            }
        }
    }

    private void Disable(AccountConfig account, AccountKey key)
    {
        // A denied read must not cause another prompt, even with a read-only config.
        _disabled.Add(key.Id);
        (key with { AutoRead = false }).Save(config, account);
    }

    private async Task ReadAsync(AccountConfig account, AccountKey key, EncryptionMode mode)
    {
        byte[]? bytes;
        try
        {
            bytes = await vault.ReadAsync(key.VaultId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex.GetBaseException() is IOException or UnauthorizedAccessException or CryptographicException
            or DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException or BadImageFormatException)
        {
            AppCore.TryGetCurrent()?.Logger.Write($"Unable to read account key: {ex.GetType().Name}");
            bytes = null;
        }
        try
        {
            lock (Sync)
            {
                if (bytes == null)
                {
                    Disable(account, key);
                    return;
                }
                if (Key?.Id != key.Id || _mode != mode || !CanRead)
                    return;
                try
                {
                    Cipher = WorkspaceCipher.Verify(mode, bytes);
                    return;
                }
                catch (CryptographicException)
                {
                    Disable(account, key);
                }
                catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException)
                {
                    Disable(account, key);
                    return;
                }
            }
            await DeleteAsync(account, key).ConfigureAwait(false);
        }
        finally
        {
            if (bytes != null)
                CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task SaveAsync(AccountConfig account, AccountKey key, byte[] bytes, WorkspaceCipher cipher)
    {
        // Reserve the UUID first. A failed OS write may already have created the entry.
        (key with { Stored = true, AutoRead = false }).Save(config, account);
        try
        {
            await vault.SaveAsync(key.VaultId, bytes).ConfigureAwait(false);
        }
        catch (Exception ex) when (!key.Stored && ex.GetBaseException() is
            DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException or BadImageFormatException)
        {
            key.Save(config, account);
            throw;
        }
        try
        {
            lock (Sync)
            {
                if (Cipher != cipher)
                    throw new OperationCanceledException("The active account changed.");
                (key with { Stored = true, AutoRead = true }).Save(config, account);
                _disabled.Remove(key.Id);
            }
        }
        catch
        {
            await DeleteAsync(account, key).ConfigureAwait(false);
            throw;
        }
    }

    private async Task DeleteAsync(AccountConfig account, AccountKey key, bool forget = false)
    {
        await vault.DeleteAsync(key.VaultId).ConfigureAwait(false);
        lock (Sync)
        {
            (key with { Stored = false, AutoRead = false }).Save(config, account);
            _disabled.Remove(key.Id);
            if (forget && Key?.Id == key.Id)
                ClearCipher();
        }
    }
}
