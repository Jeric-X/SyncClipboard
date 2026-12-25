using SyncClipboard.Server.Core.CredentialChecker;

namespace SyncClipboard.Server.Core.Services;

// The registry serializes changes to this object. Password verification, database
// access and cancellation callbacks run outside its lock.
internal sealed class UserLifetime
{
    private CancellationTokenSource? _credentialsChanged;
    private CancellationTokenSource? _disabled;
    private readonly CancellationTokenSource _deleted = new();
    private int _operations;
    private int _closures;
    private TaskCompletionSource? _drained;

    internal UserCredentials? Credentials { get; private set; }
    internal CancellationToken CredentialsChanged => _credentialsChanged?.Token ?? new(canceled: true);
    internal CancellationToken Disabled => _disabled?.Token ?? new(canceled: true);
    internal CancellationToken Deleted => _deleted.Token;

    // Keep known accounts across disable/enable. Unknown route targets and
    // background-only entries need no permanent slot in the registry.
    internal bool CanRelease => _operations == 0 && _closures == 0 && (_disabled is null || Deleted.IsCancellationRequested);

    // Publish the new signals with the credentials. The caller notifies the old
    // listeners only after releasing the authentication and registry locks.
    internal Action? SetCredentials(UserCredentials? next)
    {
        var previous = Credentials;
        var changed = _credentialsChanged;
        var disabled = next is null ? _disabled : null;
        Credentials = next;
        _credentialsChanged = next is null ? null : new();
        if (previous is null && next is not null)
            _disabled = new();

        if (previous is null)
            return null;

        return () =>
        {
            previous.BasicCache?.Dispose();
            Cancel(changed);
            Cancel(disabled);
        };
    }

    private static void Cancel(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (AggregateException)
        {
            // A failed disconnect cannot roll back the committed credential change.
        }
    }

    internal bool TryEnter()
    {
        if (Deleted.IsCancellationRequested)
            return false;

        _operations++;
        return true;
    }

    internal void Exit()
    {
        if (--_operations == 0)
            _drained?.TrySetResult();
    }

    internal Task BeginDeletion()
    {
        _closures++;
        var cancelled = _deleted.CancelAsync();
        if (_operations == 0)
            return cancelled;

        _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        return Task.WhenAll(cancelled, _drained.Task);
    }

    internal void EndDeletion() => _closures--;
}
