using Npgsql;

namespace ChronicleGate.Outbox;

public enum DispatchResult { Empty, Published, RetryScheduled, Dead, LeaseLost }

/// <summary>
/// Operator-configured single-workspace, single-message delivery operations. No hosted
/// worker or scheduling loop is started. The data source and URI must come from trusted
/// configuration; never bind these parameters or the effect delegate to a client request.
/// </summary>
public sealed class OutboxDeliveryPump
{
    private readonly Guid _workspaceId;
    private readonly NpgsqlDataSource _database;
    private readonly OutboxDispatch _dispatch;
    private readonly RabbitMqOutboxTransport _transport;

    public OutboxDeliveryPump(Guid authorizedWorkspaceId, NpgsqlDataSource database, Uri brokerEndpoint)
    {
        ArgumentNullException.ThrowIfNull(database);
        _workspaceId = authorizedWorkspaceId;
        _database = database;
        _dispatch = new OutboxDispatch(authorizedWorkspaceId);
        _transport = new RabbitMqOutboxTransport(authorizedWorkspaceId, brokerEndpoint);
    }

    /// <summary>
    /// Claim and commit at most one event before publishing. Confirmed publication is
    /// acknowledged in a fresh transaction. Uncertain publication is retryable and may
    /// duplicate; cancellation or DB failure leaves the claim recoverable by lease expiry.
    /// </summary>
    public async Task<DispatchResult> DispatchOneAsync(CancellationToken cancellationToken = default)
    {
        // One bounded operation within the 30-second lease window. The database always
        // checks its own lease deadline; client time is only a cooperative upper bound.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        OutboxClaim? claim;
        await using (var connection = await _database.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            claim = (await _dispatch.ClaimAsync(transaction, 1, ct)).SingleOrDefault();
            await transaction.CommitAsync(ct);
        }
        if (claim is null) return DispatchResult.Empty;

        try
        {
            await _transport.PublishAsync(claim.Event, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A negative or uncertain confirmation cannot mark the event delivered.
            // Keep details out of logs/results: transport exceptions can contain addresses.
            await using var connection = await _database.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var delay = Math.Min(OutboxDispatch.MaxRetryDelaySeconds, 1 << claim.Attempt);
            var changed = await _dispatch.RetryAsync(transaction, claim.Event.EventId,
                claim.LeaseToken, delay, ct);
            await transaction.CommitAsync(ct);
            return !changed ? DispatchResult.LeaseLost :
                claim.Attempt >= OutboxDispatch.MaxAttempts ? DispatchResult.Dead : DispatchResult.RetryScheduled;
        }

        await using (var connection = await _database.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            var acknowledged = await _dispatch.AcknowledgeAsync(transaction,
                claim.Event.EventId, claim.LeaseToken, ct);
            await transaction.CommitAsync(ct);
            return acknowledged ? DispatchResult.Published : DispatchResult.LeaseLost;
        }
    }

    /// <summary>
    /// Consume one event using a trusted registered database-only effect. Persisted event
    /// metadata is authoritative, not broker content. Receipt and effect commit together
    /// before the transport sends an acknowledgement. Duplicate deliveries skip the effect.
    /// A failed effect rolls back both; caller must schedule bounded retries, never hot-loop.
    /// </summary>
    public Task<BrokerDeliveryResult> ConsumeOneAsync(string consumerKey,
        Func<NpgsqlTransaction, Guid, OutboxEvent, CancellationToken, Task> databaseEffect,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseEffect);
        // Fail invalid registrations before broker access, including when the queue is empty.
        if (string.IsNullOrEmpty(consumerKey) || consumerKey.Length > 64 ||
            consumerKey.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or ':' or '-' or '_')))
            throw new ArgumentException("A bounded consumer key is required.", nameof(consumerKey));
        return _transport.ConsumeOneValidatedAsync(async (received, ct) =>
        {
            await using var connection = await _database.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var persisted = await FindPersistedAsync(connection, transaction, received.EventId, ct);
            if (persisted is null || persisted != received)
            {
                await transaction.RollbackAsync(ct);
                return false;
            }
            if (await _dispatch.TryRecordReceiptAsync(transaction, persisted.EventId, consumerKey, ct))
                await databaseEffect(transaction, _workspaceId, persisted, ct);
            await transaction.CommitAsync(ct);
            return true;
        }, cancellationToken);
    }

    private async Task<OutboxEvent?> FindPersistedAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid eventId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT event_id,event_kind,resource_id,correlation_id,causation_id,occurred_at,trace_parent
            FROM chronicle_gate.outbox WHERE workspace_id=@workspace AND event_id=@event
            FOR SHARE
            """, connection, transaction);
        cmd.Parameters.AddWithValue("workspace", _workspaceId);
        cmd.Parameters.AddWithValue("event", eventId);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new OutboxEvent(row.GetGuid(0), Enum.Parse<OutboxEventKind>(row.GetString(1)),
            row.GetGuid(2), row.GetGuid(3), row.IsDBNull(4) ? null : row.GetGuid(4),
            row.GetFieldValue<DateTimeOffset>(5), row.IsDBNull(6) ? null : row.GetString(6));
    }
}
