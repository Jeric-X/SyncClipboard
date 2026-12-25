using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Server.Core.Services;

public sealed class UserLifetimeRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, UserLifetime> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UserCredentials> _byName = new(StringComparer.Ordinal);

    internal (UserCredentials Credentials, CancellationToken Changed) Owner
    {
        get
        {
            lock (_gate)
            {
                // A concurrent rename may already have released the owner's previous name.
                var owner = _byId.Values.Single(user => user.Credentials?.IsOwner == true);
                return (owner.Credentials!, owner.CredentialsChanged);
            }
        }
    }

    internal UserCredentials? FindByName(string name)
    {
        lock (_gate)
            return _byName.GetValueOrDefault(name);
    }

    internal UserCredentials? FindById(string id)
    {
        lock (_gate)
            return _byId.GetValueOrDefault(id)?.Credentials;
    }

    internal CancellationToken CredentialsChanged(string? id, string? versionId)
    {
        lock (_gate)
            return id is not null && _byId.TryGetValue(id, out var user) && user.Credentials?.Id == versionId
                ? user.CredentialsChanged : new(canceled: true);
    }

    private UserLifetime GetOrCreate(string id)
    {
        if (!_byId.TryGetValue(id, out var user))
            _byId.Add(id, user = new UserLifetime());
        return user;
    }

    internal void Add(UserCredentials credentials)
    {
        lock (_gate)
        {
            var id = credentials.UserId;
            if (_byId.GetValueOrDefault(id)?.Credentials is not null || !_byName.TryAdd(credentials.UserName, credentials))
                throw new InvalidDataException("Invalid server account. Repair or restore server.db.");

            // The database can release an ID just before the old cleanup scope exits.
            var user = GetOrCreate(id);
            if (user.Deleted.IsCancellationRequested)
                _byId[id] = user = new UserLifetime();
            user.SetCredentials(credentials);
        }
    }

    internal Action? Replace(UserCredentials? previous, UserCredentials? next)
    {
        if (previous is null && next is null)
            return null;

        lock (_gate)
        {
            // Another user may already have taken the old name after the database commit.
            if (previous is not null && _byName.GetValueOrDefault(previous.UserName) == previous)
                _byName.Remove(previous.UserName);
            if (next is not null)
                _byName[next.UserName] = next;

            return GetOrCreate((next ?? previous!).UserId).SetCredentials(next);
        }
    }

    internal ScopeGuard? TryTrackRequest(string id, string? versionId, out CancellationToken disabled,
        out CancellationToken deleted)
    {
        lock (_gate)
        {
            disabled = deleted = new(canceled: true);
            if (!_byId.TryGetValue(id, out var user) || user.Credentials is null || user.Credentials.Id != versionId)
                return null;

            disabled = user.Disabled;
            return Track(id, user, out deleted);
        }
    }

    internal ScopeGuard? TryTrack(string id, out CancellationToken deleted)
    {
        lock (_gate)
            return Track(id, GetOrCreate(id), out deleted);
    }

    private ScopeGuard? Track(string id, UserLifetime user, out CancellationToken deleted)
    {
        deleted = user.Deleted;
        if (!user.TryEnter())
            return null;

        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                user.Exit();
                Release(id, user);
            }
        });
    }

    internal ScopeGuard Close(string id, out Task drained)
    {
        UserLifetime user;
        lock (_gate)
        {
            user = GetOrCreate(id);
            drained = user.BeginDeletion();
        }

        return new ScopeGuard(() =>
        {
            lock (_gate)
            {
                user.EndDeletion();
                Release(id, user);
            }
        });
    }

    private void Release(string id, UserLifetime user)
    {
        if (user.CanRelease && _byId.GetValueOrDefault(id) == user)
            _byId.Remove(id);
    }

    internal async Task RunBackgroundAsync(string userId, Func<CancellationToken, Task> action, CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        using var work = TryTrack(userId, out var deleted);
        if (work is null)
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, deleted);
        try
        {
            await action(linked.Token);
        }
        catch (OperationCanceledException) when (deleted.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            // The caller can continue cleaning other accounts.
        }
    }
}
