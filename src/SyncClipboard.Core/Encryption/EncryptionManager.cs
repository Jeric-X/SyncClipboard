using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models.UserConfigs;

namespace SyncClipboard.Core.Encryption;

public enum EncryptionStatus
{
    Disconnected, Checking, Plain, Setup, ModeMismatch, WaitingForKeychain, Locked, Unlocked, Error
}

internal enum EncryptionChangeResult { Cancelled, Changed, MissingVersion, Applied }

internal enum EncryptionIssue { None, AccessDenied, InvalidConfig, InvalidCheck, Unavailable }

internal sealed record EncryptionState(
    EncryptionStatus Status, AccountConfig? Account = null, EncryptionMode? Mode = null,
    bool Required = false, bool IsStorage = false, bool HasStoredKey = false, bool Remembered = false,
    EncryptionIssue Issue = EncryptionIssue.None)
{
    internal bool CanClearStorage => IsStorage && Status == EncryptionStatus.ModeMismatch;
    internal bool CanResetStorage => IsStorage && Required &&
        (Status == EncryptionStatus.Locked || Status == EncryptionStatus.Error && Issue == EncryptionIssue.InvalidConfig);

    internal bool NeedsAction => Status is EncryptionStatus.Setup or EncryptionStatus.ModeMismatch
        or EncryptionStatus.Locked or EncryptionStatus.WaitingForKeychain || Issue == EncryptionIssue.InvalidCheck;

    internal bool Matches(string type, string id) => Account?.AccountType == type && Account.AccountId == id;
}

// Owns the current account's policy and local key. Remote requests belong to the server.
public sealed class EncryptionManager : IDisposable
{
    internal const int MinimumPasswordLength = 12;
    private readonly AccountKeyStore _keys;
    internal Lock Sync => _keys.Sync;
    private volatile EncryptionState _state = new(EncryptionStatus.Disconnected);
    internal EncryptionState State => _state;
    public EncryptionStatus Status => State.Status;
    internal event Action? Changed;

    public EncryptionManager(ConfigManager config) : this((ConfigBase)config) { }
    internal EncryptionManager(ConfigBase config, IDesktopKeyStore? keyStore = null)
    {
        _keys = new(config, keyStore ?? DesktopKeyStore.Instance);
        _keys.Changed += OnKeyChanged;
    }

    // The server holds Sync when selecting an account or applying a remote result.
    internal void Select(AccountConfig? account, bool required, bool storage)
    {
        var reuse = _keys.Select(account);
        if (!required)
            _keys.ClearCipher();
        Publish(new(EncryptionStatus.Checking, account, reuse ? State.Mode : null, required, storage));
    }

    internal void Disconnect()
    {
        lock (Sync)
        {
            _keys.Select(null);
            Publish(new(EncryptionStatus.Disconnected));
        }
    }

    private void OnKeyChanged() => Publish(State);

    private void Publish(EncryptionState state)
    {
        var status = ResolveStatus(state);
        var next = state with
        {
            Status = status,
            HasStoredKey = _keys.Key?.Stored == true,
            Remembered = status == EncryptionStatus.Unlocked && _keys.CanRead
        };
        if (State == next)
            return;

        _state = next;
        Changed?.Invoke();
    }

    private EncryptionStatus ResolveStatus(EncryptionState state)
    {
        if (state.Status == EncryptionStatus.Disconnected)
            return EncryptionStatus.Disconnected;
        if (_keys.IsPending)
            return EncryptionStatus.WaitingForKeychain;
        if (state.Issue != EncryptionIssue.None)
            return EncryptionStatus.Error;
        if (state.Mode == null)
            return EncryptionStatus.Checking;
        if (state.Mode.Enabled != state.Required)
        {
            // Only storage clients can initialize an empty destination themselves.
            return state.IsStorage && state.Required ? EncryptionStatus.Setup : EncryptionStatus.ModeMismatch;
        }
        if (!state.Required)
            return EncryptionStatus.Plain;
        if (state.Mode.Check == null)
            return EncryptionStatus.Setup;
        return _keys.Cipher == null ? EncryptionStatus.Locked : EncryptionStatus.Unlocked;
    }

    // The caller holds Sync only until the OS operation is registered.
    internal Task Observe(EncryptionMode mode, bool required)
    {
        if (State.Mode == mode && State.Required == required && Status is EncryptionStatus.Unlocked or EncryptionStatus.Plain)
            return Task.CompletedTask;

        var issue = required && !State.IsStorage && mode.Check != null && !EncryptionMode.IsValidCheck(mode.Check)
            ? EncryptionIssue.InvalidCheck : EncryptionIssue.None;
        var next = State with { Mode = mode, Required = required, Issue = issue };
        var useKey = required && mode.Enabled && issue == EncryptionIssue.None;
        var pending = _keys.Restore(useKey ? mode : null);
        Publish(next);
        return pending;
    }

    internal void ReportFailure(Exception exception) =>
        Publish(State with { Issue = EncryptionSyncException.Classify(exception) });

    internal WorkspaceCipher? GetCipher(EncryptionMode mode)
    {
        if (State.Mode != mode)
            throw new OperationCanceledException("Encryption settings changed.");
        return Status switch
        {
            EncryptionStatus.Unlocked when _keys.Cipher is { } cipher => cipher,
            EncryptionStatus.Plain => null,
            _ => throw new EncryptionSyncException(Status, State.IsStorage)
        };
    }

    internal Task UseKey(EncryptionMode mode, byte[] bytes, bool remember)
    {
        var pending = _keys.Install(mode, bytes, remember);
        Publish(State with { Mode = mode, Issue = EncryptionIssue.None });
        return pending;
    }

    public Task LockAsync() => _keys.ForgetAsync();

    internal Task RemoveAccountKeyAsync(AccountConfig account, Guid id) => _keys.RemoveAsync(account, id);

    public void Dispose() => Disconnect();
}
