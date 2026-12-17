using Cordis;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.MetaphysicsProfiles;

public sealed class MetaphysicsProfileStore : IMetaphysicsProfiles, IAsyncDisposable
{
    private sealed record Entry(MetaphysicsProfileScope Scope, MetaphysicsPrivateProfile Profile, DateTimeOffset ExpiresAt);

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);
    private const int MaxPerSession = 32;
    private const int MaxTotal = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly PeriodicTimer _timer;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _cleanupTask;
    private readonly TaskCompletionSource _disposedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;
    private bool _disposing;

    public MetaphysicsProfileStore(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _clock);
        _cleanupTask = CleanupExpiredAsync();
    }

    public string Put(MetaphysicsProfileScope scope, BirthProfile profile, bool isDemo = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateScope(scope);
        lock (_gate)
        {
            ThrowIfDisposed();
            PruneExpired();
            var inSession = _entries.Values.Count(entry =>
                string.Equals(entry.Scope.SessionId, scope.SessionId, StringComparison.Ordinal));
            if (_entries.Count >= MaxTotal || inSession >= MaxPerSession)
                throw new MetaphysicsException("profile-capacity", "请先清除未使用的出生资料，再重试。");

            string reference;
            do reference = Guid.NewGuid().ToString("N");
            while (_entries.ContainsKey(reference));

            _entries.Add(reference, new Entry(
                scope,
                new MetaphysicsPrivateProfile(profile, isDemo),
                _clock.GetUtcNow() + Lifetime));
            return reference;
        }
    }

    public MetaphysicsPrivateProfile Get(MetaphysicsProfileScope scope, string reference)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            PruneExpired();
            if (IsValidScope(scope)
                && IsReference(reference)
                && _entries.TryGetValue(reference, out var entry)
                && IsAuthorized(scope, entry.Scope))
                return entry.Profile;
        }

        throw NotFound();
    }

    public void Remove(MetaphysicsProfileScope scope, string reference)
    {
        lock (_gate)
        {
            if (_disposed) return;
            PruneExpired();
            if (IsValidScope(scope)
                && IsReference(reference)
                && _entries.TryGetValue(reference, out var entry)
                && IsAuthorized(scope, entry.Scope))
                _entries.Remove(reference);
        }
    }

    public void Clear(object identity)
    {
        if (identity is null) return;
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var reference in _entries
                         .Where(pair => ReferenceEquals(pair.Value.Scope.Identity, identity))
                         .Select(pair => pair.Key)
                         .ToArray())
                _entries.Remove(reference);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var owner = false;
        lock (_gate)
        {
            if (!_disposing)
            {
                _disposing = true;
                _disposed = true;
                _entries.Clear();
                owner = true;
            }
        }

        if (owner)
        {
            try
            {
                _stop.Cancel();
                _timer.Dispose();
                await _cleanupTask.ConfigureAwait(false);
                _stop.Dispose();
                _disposedCompletion.TrySetResult();
            }
            catch (Exception exception)
            {
                _disposedCompletion.TrySetException(exception);
                throw;
            }
        }
        else
        {
            await _disposedCompletion.Task.ConfigureAwait(false);
        }
    }

    private async Task CleanupExpiredAsync()
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    PruneExpired();
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    private void PruneExpired()
    {
        var now = _clock.GetUtcNow();
        foreach (var reference in _entries
                     .Where(pair => pair.Value.ExpiresAt <= now)
                     .Select(pair => pair.Key)
                     .ToArray())
            _entries.Remove(reference);
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    private static void ValidateScope(MetaphysicsProfileScope scope)
    {
        if (!IsValidScope(scope))
            throw new MetaphysicsException("profile-scope-required", "需要可信的会话与工作区上下文。");
    }

    private static bool IsValidScope(MetaphysicsProfileScope? scope)
        => scope is not null
           && !string.IsNullOrWhiteSpace(scope.SessionId)
           && !string.IsNullOrWhiteSpace(scope.WorkspaceId)
           && scope.Identity is not null;

    private static bool IsReference(string? reference)
        => reference is not null && Guid.TryParseExact(reference, "N", out _);

    private static bool IsAuthorized(MetaphysicsProfileScope requested, MetaphysicsProfileScope stored)
        => string.Equals(requested.SessionId, stored.SessionId, StringComparison.Ordinal)
           && string.Equals(requested.WorkspaceId, stored.WorkspaceId, StringComparison.Ordinal)
           && ReferenceEquals(requested.Identity, stored.Identity);

    private static MetaphysicsException NotFound()
        => new("profile-not-found", "出生资料不存在、已过期或不可访问。");
}
