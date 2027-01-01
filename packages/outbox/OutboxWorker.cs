using Npgsql;

namespace ChronicleGate.Outbox;

public enum OutboxWorkerMode { RabbitMq, Consolidated }
public enum OutboxPassStop { Empty, Limit, Failed, TimedOut, Busy }

public sealed record OutboxPassResult(
    int Iterations, int Published, int Consumed, int Rejected, int Retries, int Dead,
    int LeaseLost, OutboxPassStop Stop);

/// <summary>
/// A bounded, explicit worker pass for one operator-approved workspace. No automatic
/// scheduling, untrusted callbacks, broker failover, or external effects. The selected
/// mode must be fixed for the lifetime of a deployment and not switched on failures.
/// </summary>
public sealed class OutboxWorker : IOutboxPassWorker
{
    public const int MaxIterations = 10;
    public const int PassTimeoutSeconds = 30;
    private readonly NpgsqlDataSource _database;
    private readonly OutboxDispatch _dispatch;
    private readonly OutboxDeliveryPump? _pump;
    private readonly OutboxEventCountProjection _projection;
    private readonly Guid _workspaceId;
    private int _running;

    public Guid WorkspaceId => _workspaceId;
    public OutboxWorkerMode Mode { get; }

    private OutboxWorker(Guid authorizedWorkspaceId, NpgsqlDataSource database, OutboxWorkerMode mode,
        Uri? endpoint)
    {
        ArgumentNullException.ThrowIfNull(database);
        _workspaceId = authorizedWorkspaceId;
        _database = database;
        _dispatch = new OutboxDispatch(authorizedWorkspaceId);
        _projection = new OutboxEventCountProjection(authorizedWorkspaceId);
        Mode = mode;
        if (mode == OutboxWorkerMode.RabbitMq)
            _pump = new OutboxDeliveryPump(authorizedWorkspaceId, database,
                endpoint ?? throw new ArgumentNullException(nameof(endpoint)));
    }

    public static OutboxWorker RabbitMq(Guid authorizedWorkspaceId, NpgsqlDataSource database, Uri endpoint) =>
        new(authorizedWorkspaceId, database, OutboxWorkerMode.RabbitMq, endpoint);

    public static OutboxWorker Consolidated(Guid authorizedWorkspaceId, NpgsqlDataSource database) =>
        new(authorizedWorkspaceId, database, OutboxWorkerMode.Consolidated, null);

    /// <summary>
    /// At most ten iterations; each broker iteration claims/publishes one and consumes one.
    /// A failure stops the pass (no hot retry), while an empty iteration completes normally.
    /// Cancellation of the caller propagates. The internal deadline is cooperative.
    /// Published and consumed count successful operation returns, not unique events;
    /// the projection, not these pass counters, records deduplicated events.
    /// </summary>
    public async Task<OutboxPassResult> RunPassAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxIterations) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            return new(0, 0, 0, 0, 0, 0, 0, OutboxPassStop.Busy);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(PassTimeoutSeconds));
        var ct = deadline.Token;
        int iterations = 0, published = 0, consumed = 0, rejected = 0, retries = 0, dead = 0, leaseLost = 0;
        OutboxPassResult Result(OutboxPassStop stop) =>
            new(iterations, published, consumed, rejected, retries, dead, leaseLost, stop);

        try
        {
            for (; iterations < limit;)
            {
                ct.ThrowIfCancellationRequested();
                iterations++;
                var dispatch = _pump is null
                    ? await ProcessConsolidatedAsync(ct)
                    : await _pump.DispatchOneAsync(ct);
                bool dispatchFailed = false;
                switch (dispatch)
                {
                    case DispatchResult.Published:
                        if (_pump is null) consumed++;
                        else published++;
                        break;
                    case DispatchResult.RetryScheduled: retries++; dispatchFailed = true; break;
                    case DispatchResult.Dead: dead++; dispatchFailed = true; break;
                    case DispatchResult.LeaseLost: leaseLost++; dispatchFailed = true; break;
                }

                if (_pump is null)
                {
                    if (dispatchFailed) return Result(OutboxPassStop.Failed);
                    if (dispatch == DispatchResult.Empty) return Result(OutboxPassStop.Empty);
                    continue;
                }
                // Even after a rejected publish, allow one consume to relieve queue pressure.
                // Never loop on failure; the pass returns after this bounded attempt.
                var delivery = await _pump.ConsumeOneAsync(
                    OutboxEventCountProjection.ConsumerKey, _projection.ApplyAsync, ct);
                if (delivery == BrokerDeliveryResult.Delivered) consumed++;
                if (delivery == BrokerDeliveryResult.Rejected) rejected++;
                if (dispatchFailed) return Result(OutboxPassStop.Failed);
                if (dispatch == DispatchResult.Empty && delivery == BrokerDeliveryResult.Empty)
                    return Result(OutboxPassStop.Empty);
            }
            return Result(OutboxPassStop.Limit);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result(OutboxPassStop.TimedOut);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // No exception text escapes: broker URLs and connection errors may contain secrets.
            // Any committed work is discoverable through database delivery state/receipt.
            return Result(OutboxPassStop.Failed);
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    // Brokerless, explicitly configured mode. Claim in its own transaction to persist
    // the attempt. Receipt, projection, and fenced delivery acknowledgement then share
    // a second transaction. A failure rolls all three back; the lease survives crashes.
    private async Task<DispatchResult> ProcessConsolidatedAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        OutboxClaim? claim;
        await using (var connection = await _database.OpenConnectionAsync(ct))
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            claim = (await _dispatch.ClaimAsync(tx, 1, ct)).SingleOrDefault();
            await tx.CommitAsync(ct);
        }
        if (claim is null) return DispatchResult.Empty;

        try
        {
            await using var connection = await _database.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            if (await _dispatch.TryRecordReceiptAsync(tx, claim.Event.EventId,
                    OutboxEventCountProjection.ConsumerKey, ct))
                await _projection.ApplyAsync(tx, _workspaceId, claim.Event, ct);
            if (!await _dispatch.AcknowledgeAsync(tx, claim.Event.EventId, claim.LeaseToken, ct))
            {
                await tx.RollbackAsync(ct);
                return DispatchResult.LeaseLost;
            }
            await tx.CommitAsync(ct);
            return DispatchResult.Published;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The failed transaction has been disposed. If commit was uncertain,
            // fencing prevents retry of an already-delivered claim.
            await using var connection = await _database.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            var changed = await _dispatch.RetryAsync(tx, claim.Event.EventId, claim.LeaseToken,
                Math.Min(OutboxDispatch.MaxRetryDelaySeconds, 1 << claim.Attempt), ct);
            await tx.CommitAsync(ct);
            return !changed ? DispatchResult.LeaseLost :
                claim.Attempt >= OutboxDispatch.MaxAttempts ? DispatchResult.Dead : DispatchResult.RetryScheduled;
        }
    }
}
