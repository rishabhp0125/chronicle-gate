using ChronicleGate.Cache;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace ChronicleGate.Cache.Tests;

public sealed class ExecutionHintCacheTests
{
    private static readonly Guid Workspace = Guid.Parse("b635f422-3183-4664-a369-972b18cf3cdc");
    private static readonly Guid OtherWorkspace = Guid.Parse("54672462-7276-4c56-97ee-0c5c2c3a3d1b");
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long GetTimestamp() => ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan duration) => ticks += duration.Ticks;
    }

    private static ExecutionHintKey Key(int id, Guid? workspace = null) =>
        new(workspace ?? Workspace, new Guid(id, 0, 0, new byte[8]));

    [Fact]
    public async Task LocalCacheExpiresWithoutAccessExtensionAndRejectsUnscopedOrUnboundedData()
    {
        var clock = new ManualClock();
        var cache = new ExecutionHintCache(clock: clock);
        var key = Key(1);
        Assert.Null(await cache.ReadAsync(key));
        await cache.WriteAsync(key, new(2, 9), Lifetime);
        Assert.Equal(new ExecutionHint(2, 9), await cache.ReadAsync(key));
        Assert.Null(await cache.ReadAsync(Key(1, OtherWorkspace)));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(new ExecutionHint(2, 9), await cache.ReadAsync(key));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await cache.ReadAsync(key));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.ReadAsync(default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            cache.WriteAsync(key, new(-1, 1), Lifetime));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            cache.WriteAsync(key, new(1, 2), TimeSpan.FromSeconds(61)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            cache.WriteAsync(key, new(1, 2), TimeSpan.Zero));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.ReadAsync(key, cancellation.Token));
    }

    [Fact]
    public async Task LocalCacheIsBoundedAndCollisionsNeverReturnAnotherKey()
    {
        var cache = new ExecutionHintCache();
        for (var i = 1; i <= ExecutionHintCache.SlotCount + 1; i++)
            await cache.WriteAsync(Key(i), new(i, i), Lifetime);
        var hits = 0;
        for (var i = 1; i <= ExecutionHintCache.SlotCount + 1; i++)
        {
            var hint = await cache.ReadAsync(Key(i));
            if (hint is null) continue;
            Assert.Equal(new ExecutionHint(i, i), hint.Value);
            hits++;
        }
        Assert.InRange(hits, 1, ExecutionHintCache.SlotCount);
    }

    [Fact]
    public async Task ActualRedisHasSharedScopedHintsFiniteSlotsTtlAndBoundedOutageFallback()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var container = new RedisBuilder().WithImage("redis:7.4-alpine").Build();
        await container.StartAsync(ct);
        using var client = await ConnectionMultiplexer.ConnectAsync(
            ExecutionHintCache.BoundedRedisConfiguration(container.GetConnectionString()));
        var cache = new ExecutionHintCache(client);
        var peer = new ExecutionHintCache(client);
        var key = Key(1);
        await cache.WriteAsync(key, new(5, 13), Lifetime, ct);
        Assert.Equal(new ExecutionHint(5, 13), await peer.ReadAsync(key, ct));
        Assert.Null(await peer.ReadAsync(Key(1, OtherWorkspace), ct));

        // Inspect only the disposable test database, never a deployed Redis.
        var server = client.GetServer(client.GetEndPoints().Single());
        var db = client.GetDatabase();
        var redisKey = Assert.Single(server.Keys(pattern: "cg:execution-hints:v1:*"));
        var ttl = await db.KeyTimeToLiveAsync(redisKey);
        Assert.NotNull(ttl);
        Assert.InRange(ttl.Value.TotalSeconds, 0.1, Lifetime.TotalSeconds);
        // Tampered/malformed or foreign values must look like cache misses.
        await db.StringSetAsync(redisKey, $"{OtherWorkspace:N}:{key.ExecutionId:N}:7:9", Lifetime);
        Assert.Null(await cache.ReadAsync(key, ct));
        await db.StringSetAsync(redisKey, "unparseable", Lifetime);
        Assert.Null(await cache.ReadAsync(key, ct));
        await cache.WriteAsync(key, new(5, 13), TimeSpan.FromSeconds(1), ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1500), ct);
        Assert.Null(await peer.ReadAsync(key, ct));

        for (var i = 1; i <= ExecutionHintCache.SlotCount + 1; i++)
            await cache.WriteAsync(Key(i), new(i, i), Lifetime, ct);
        Assert.InRange(await server.DatabaseSizeAsync(), 1L, (long)ExecutionHintCache.SlotCount);
        var hits = 0;
        for (var i = 1; i <= ExecutionHintCache.SlotCount + 1; i++)
        {
            var found = await peer.ReadAsync(Key(i), ct);
            if (found is null) continue;
            Assert.Equal(new ExecutionHint(i, i), found.Value);
            hits++;
        }
        Assert.InRange(hits, 1, ExecutionHintCache.SlotCount);

        // Outage fallback holds only fresh local writes (not stale replicas).
        var clock = new ManualClock();
        var outage = new ExecutionHintCache(client, clock);
        await container.StopAsync(ct);
        var outageKey = Key(2049);
        await outage.WriteAsync(outageKey, new(3, 4), Lifetime, ct);
        Assert.Equal(new ExecutionHint(3, 4), await outage.ReadAsync(outageKey, ct));
        Assert.Null(await outage.ReadAsync(Key(2049, OtherWorkspace), ct));
        clock.Advance(Lifetime);
        Assert.Null(await outage.ReadAsync(outageKey, ct));
    }
}
