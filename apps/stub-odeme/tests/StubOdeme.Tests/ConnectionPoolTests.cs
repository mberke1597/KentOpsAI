using StubOdeme.Pool;

namespace StubOdeme.Tests;

public sealed class ConnectionPoolTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void NewPool_IsEmptyAndFullyIdle()
    {
        using var pool = new ConnectionPool(3);

        Assert.Equal(3, pool.Max);
        Assert.Equal(0, pool.Used);
        Assert.Equal(3, pool.Idle);
        Assert.False(pool.LeakMode);
        Assert.Equal(0, pool.LeakedConnections);
    }

    [Fact]
    public void Constructor_RejectsNonPositiveSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionPool(0));
    }

    [Fact]
    public async Task Acquire_CountsUsedAndDisposeReleases()
    {
        using var pool = new ConnectionPool(2);

        var lease = await pool.TryAcquireAsync(ShortTimeout);
        Assert.NotNull(lease);
        Assert.Equal(1, pool.Used);
        Assert.Equal(1, pool.Idle);

        lease.Dispose();
        Assert.Equal(0, pool.Used);
        Assert.Equal(2, pool.Idle);
    }

    [Fact]
    public async Task Dispose_IsIdempotent_AndDoesNotOverReleaseSlots()
    {
        using var pool = new ConnectionPool(1);
        var first = await pool.TryAcquireAsync(ShortTimeout);
        first!.Dispose();
        first.Dispose();

        var second = await pool.TryAcquireAsync(ShortTimeout);
        Assert.NotNull(second);
        Assert.Null(await pool.TryAcquireAsync(ShortTimeout));
        Assert.Equal(1, pool.Used);
    }

    [Fact]
    public async Task Exhausted_ReturnsNullWithinTimeout()
    {
        using var pool = new ConnectionPool(2);
        var a = await pool.TryAcquireAsync(ShortTimeout);
        var b = await pool.TryAcquireAsync(ShortTimeout);

        var started = DateTime.UtcNow;
        var c = await pool.TryAcquireAsync(TimeSpan.FromMilliseconds(200));

        Assert.Null(c);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(150));
        Assert.Equal(2, pool.Used);
        Assert.Equal(0, pool.Idle);

        a!.Dispose();
        b!.Dispose();
    }

    [Fact]
    public async Task Waiter_GetsConnectionWhenOneIsReleased()
    {
        using var pool = new ConnectionPool(1);
        var held = await pool.TryAcquireAsync(ShortTimeout);

        var waiter = pool.TryAcquireAsync(TimeSpan.FromSeconds(2));
        held!.Dispose();

        Assert.NotNull(await waiter);
    }

    [Fact]
    public async Task LeakMode_KeepsReleasedConnectionsUsed()
    {
        using var pool = new ConnectionPool(3);
        pool.EnableLeakMode();

        for (var i = 0; i < 2; i++)
        {
            using var lease = await pool.TryAcquireAsync(ShortTimeout);
        }

        Assert.True(pool.LeakMode);
        Assert.Equal(2, pool.LeakedConnections);
        Assert.Equal(2, pool.Used);
        Assert.Equal(1, pool.Idle);
    }

    [Fact]
    public async Task LeakMode_EventuallyExhaustsThePool()
    {
        using var pool = new ConnectionPool(2);
        pool.EnableLeakMode();

        for (var i = 0; i < 2; i++)
        {
            using var lease = await pool.TryAcquireAsync(ShortTimeout);
        }

        Assert.Null(await pool.TryAcquireAsync(ShortTimeout));
    }

    [Fact]
    public async Task Reset_FreesLeakedConnectionsAndTurnsLeakOff()
    {
        using var pool = new ConnectionPool(2);
        pool.EnableLeakMode();
        for (var i = 0; i < 2; i++)
        {
            using var lease = await pool.TryAcquireAsync(ShortTimeout);
        }

        var freed = pool.Reset();

        Assert.Equal(2, freed);
        Assert.False(pool.LeakMode);
        Assert.Equal(0, pool.LeakedConnections);
        Assert.Equal(0, pool.Used);
        Assert.Equal(2, pool.Idle);
        Assert.NotNull(await pool.TryAcquireAsync(ShortTimeout));
    }

    [Fact]
    public async Task Reset_WithoutLeaks_FreesNothing()
    {
        using var pool = new ConnectionPool(2);
        var lease = await pool.TryAcquireAsync(ShortTimeout);

        Assert.Equal(0, pool.Reset());
        Assert.Equal(1, pool.Used);

        lease!.Dispose();
        Assert.Equal(0, pool.Used);
    }

    [Fact]
    public async Task Snapshot_ReflectsCurrentState()
    {
        using var pool = new ConnectionPool(4);
        pool.EnableLeakMode();
        using (await pool.TryAcquireAsync(ShortTimeout)) { }

        var state = pool.Snapshot();

        Assert.Equal(new PoolState(4, 1, 3, true, 1), state);
    }
}
