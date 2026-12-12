namespace StubOdeme.Pool;

/// <summary>
/// In-memory simulated database connection pool. Leases are acquired with a timeout and released on Dispose.
/// Leak mode makes every release a no-op (the connection is "leaked") until <see cref="Reset"/> frees them.
/// </summary>
public sealed class ConnectionPool : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slots;
    private int _used;
    private int _leaked;
    private bool _leakMode;

    public ConnectionPool(int max)
    {
        if (max < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(max), max, "Pool size must be at least 1.");
        }

        Max = max;
        _slots = new SemaphoreSlim(max, max);
    }

    public int Max { get; }

    public int Used
    {
        get { lock (_gate) { return _used; } }
    }

    public int Idle
    {
        get { lock (_gate) { return Max - _used; } }
    }

    public int LeakedConnections
    {
        get { lock (_gate) { return _leaked; } }
    }

    public bool LeakMode
    {
        get { lock (_gate) { return _leakMode; } }
    }

    /// <summary>Waits up to <paramref name="timeout"/> for a free connection. Returns null when the pool stays exhausted.</summary>
    public async Task<PoolLease?> TryAcquireAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!await _slots.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        lock (_gate)
        {
            _used++;
        }

        return new PoolLease(this);
    }

    /// <summary>Turns leak mode on: from now on every released lease stays leaked.</summary>
    public void EnableLeakMode()
    {
        lock (_gate)
        {
            _leakMode = true;
        }
    }

    /// <summary>Turns leak mode off and frees every leaked connection. Returns how many were freed.</summary>
    public int Reset()
    {
        int freed;
        lock (_gate)
        {
            _leakMode = false;
            freed = _leaked;
            _leaked = 0;
            _used -= freed;
        }

        if (freed > 0)
        {
            _slots.Release(freed);
        }

        return freed;
    }

    public PoolState Snapshot()
    {
        lock (_gate)
        {
            return new PoolState(Max, _used, Max - _used, _leakMode, _leaked);
        }
    }

    internal void Release(PoolLease lease)
    {
        lock (_gate)
        {
            if (lease.IsReleased)
            {
                return;
            }

            lease.MarkReleased();
            if (_leakMode)
            {
                _leaked++;
                return;
            }

            _used--;
        }

        _slots.Release();
    }

    public void Dispose() => _slots.Dispose();
}

public sealed class PoolLease : IDisposable
{
    private readonly ConnectionPool _pool;

    internal PoolLease(ConnectionPool pool)
    {
        _pool = pool;
    }

    internal bool IsReleased { get; private set; }

    internal void MarkReleased() => IsReleased = true;

    public void Dispose() => _pool.Release(this);
}

public sealed record PoolState(int Max, int Used, int Idle, bool LeakMode, int LeakedConnections);
