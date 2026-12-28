using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using StackExchange.Redis;

namespace ChronicleGate.Cache;

// Opaque references supplied only by trusted server code after authorization.
// These hints are never an authority for access, replay state or policy decisions.
public readonly record struct ExecutionHintKey(Guid WorkspaceId, Guid ExecutionId);
public readonly record struct ExecutionHint(long ProcessedCount, long LastObservedSequence);

/// <summary>
/// Bounded, non-authoritative progress hints. A collision, expiry, capacity
/// pressure, malformed value or unavailable cache is a normal miss.
/// </summary>
public sealed class ExecutionHintCache
{
    public const int SlotCount = 1024;
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromSeconds(60);
    private const int MaxValueLength = 110;
    private readonly IDatabase? redis;
    private readonly TimeProvider clock;
    private readonly Entry?[] slots = new Entry?[SlotCount];
    private readonly object gate = new();
    private readonly SemaphoreSlim redisConcurrency = new(8);

    private sealed record Entry(ExecutionHintKey Key, ExecutionHint Hint, long Timestamp, TimeSpan Lifetime);

    // Borrow a server-owned multiplexer; do not open one connection per request.
    // Omit Redis in the consolidated profile for a bounded process-local cache.
    public ExecutionHintCache(IConnectionMultiplexer? multiplexer = null, TimeProvider? clock = null)
    {
        this.redis = multiplexer?.GetDatabase();
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Configure a server-owned multiplexer before connecting. Never log this configuration.</summary>
    public static ConfigurationOptions BoundedRedisConfiguration(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ConnectRetry = 0;
        options.ConnectTimeout = 1000;
        options.SyncTimeout = 1000;
        options.AsyncTimeout = 1000;
        options.BacklogPolicy = BacklogPolicy.FailFast;
        return options;
    }

    public async Task<ExecutionHint?> ReadAsync(ExecutionHintKey key, CancellationToken cancellationToken = default)
    {
        Validate(key);
        cancellationToken.ThrowIfCancellationRequested();
        var slot = Slot(key);
        if (redis is null) return ReadLocal(key, slot);

        // No waiting queue: cache pressure is a miss, not additional request work.
        if (!redisConcurrency.Wait(0)) return null;
        try
        {
            var value = await redis.StringGetAsync(RedisKeyFor(slot)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ForgetLocal(key, slot);
            // A healthy remote miss is authoritative about cache absence only;
            // never serve old local hints after recovery.
            return Decode(key, value);
        }
        catch (RedisException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ReadLocal(key, slot);
        }
        finally
        {
            redisConcurrency.Release();
        }
    }

    public async Task WriteAsync(ExecutionHintKey key, ExecutionHint hint, TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        Validate(key);
        if (hint.ProcessedCount < 0 || hint.LastObservedSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(hint));
        if (lifetime < TimeSpan.FromSeconds(1) || lifetime > MaxLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        cancellationToken.ThrowIfCancellationRequested();
        var slot = Slot(key);
        if (redis is null)
        {
            WriteLocal(key, hint, slot, lifetime);
            return;
        }

        if (!redisConcurrency.Wait(0)) return;
        try
        {
            await redis.StringSetAsync(RedisKeyFor(slot), Encode(key, hint), lifetime).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ForgetLocal(key, slot);
        }
        catch (RedisException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteLocal(key, hint, slot, lifetime);
        }
        finally
        {
            redisConcurrency.Release();
        }
    }

    private static void Validate(ExecutionHintKey key)
    {
        if (key.WorkspaceId == Guid.Empty || key.ExecutionId == Guid.Empty)
            throw new ArgumentException("Nonempty scoped identifiers required.", nameof(key));
    }

    // Fixed namespace and fixed slots bound server-side key count and local
    // memory, even if callers produce endlessly many unique workspace/record IDs.
    // Verify both keys on reads; hash collisions may evict but cannot expose another hint.
    private static int Slot(ExecutionHintKey key)
    {
        Span<byte> bytes = stackalloc byte[32];
        key.WorkspaceId.TryWriteBytes(bytes[..16]);
        key.ExecutionId.TryWriteBytes(bytes[16..]);
        return (int)(BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(bytes)) % SlotCount);
    }

    private static RedisKey RedisKeyFor(int slot) =>
        "cg:execution-hints:v1:" + slot.ToString(CultureInfo.InvariantCulture);

    private static RedisValue Encode(ExecutionHintKey key, ExecutionHint hint) =>
        FormattableString.Invariant($"{key.WorkspaceId:N}:{key.ExecutionId:N}:{hint.ProcessedCount}:{hint.LastObservedSequence}");

    private static ExecutionHint? Decode(ExecutionHintKey key, RedisValue value)
    {
        if (value.IsNull || value.Length() > MaxValueLength) return null;
        var raw = (string?)value;
        if (raw is null) return null;
        var fields = raw.Split(':');
        if (fields.Length != 4 ||
            !Guid.TryParseExact(fields[0], "N", out var workspace) || workspace != key.WorkspaceId ||
            !Guid.TryParseExact(fields[1], "N", out var execution) || execution != key.ExecutionId ||
            !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
            !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
            return null;
        return new ExecutionHint(count, sequence);
    }

    private ExecutionHint? ReadLocal(ExecutionHintKey key, int slot)
    {
        lock (gate)
        {
            var value = slots[slot];
            if (value is null) return null;
            if (clock.GetElapsedTime(value.Timestamp) >= value.Lifetime)
            {
                slots[slot] = null;
                return null;
            }
            return value.Key == key ? value.Hint : null;
        }
    }

    private void WriteLocal(ExecutionHintKey key, ExecutionHint hint, int slot, TimeSpan lifetime)
    {
        lock (gate) slots[slot] = new Entry(key, hint, clock.GetTimestamp(), lifetime);
    }

    private void ForgetLocal(ExecutionHintKey key, int slot)
    {
        lock (gate)
        {
            if (slots[slot]?.Key == key) slots[slot] = null;
        }
    }
}
