using System.Diagnostics;
using Npgsql;

namespace ChronicleGate.Outbox;

public sealed record OutboxClaim(OutboxEvent Event, Guid LeaseToken, DateTimeOffset LeaseUntil, int Attempt);

/// <summary>
/// Durable workspace-scoped delivery bookkeeping. The workspace must come from
/// trusted server authorization. Every call participates in the caller transaction.
/// Commit a claim before dispatch, then acknowledge or retry in a fresh transaction.
/// This class performs no network calls or external effects.
/// </summary>
public sealed class OutboxDispatch
{
    public const int MaxAttempts = 5;
    public const int LeaseSeconds = 30;
    public const int MaxRetryDelaySeconds = 300;
    private readonly Guid workspaceId;

    public OutboxDispatch(Guid authorizedWorkspaceId)
    {
        if (authorizedWorkspaceId == Guid.Empty)
            throw new ArgumentException("Authorized workspace is required.", nameof(authorizedWorkspaceId));
        workspaceId = authorizedWorkspaceId;
    }

    public async Task<IReadOnlyList<OutboxClaim>> ClaimAsync(NpgsqlTransaction transaction, int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > TransactionalOutbox.MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var connection = GetConnection(transaction);

        // Bound cleanup as well as claims: exhausted leases after a worker crash
        // are terminal, but do not block other workers or sweep the whole table.
        await using (var exhausted = new NpgsqlCommand("""
            WITH expired AS (
                SELECT event_id FROM chronicle_gate.outbox
                WHERE workspace_id=@workspace AND delivered_at IS NULL AND dead_at IS NULL
                    AND attempts >= @max AND (lease_until IS NULL OR lease_until <= statement_timestamp())
                ORDER BY occurred_at,event_id LIMIT @limit FOR UPDATE SKIP LOCKED
            )
            UPDATE chronicle_gate.outbox o SET dead_at=statement_timestamp(),lease_token=NULL,lease_until=NULL
            FROM expired WHERE o.workspace_id=@workspace AND o.event_id=expired.event_id
            """, connection, transaction))
        {
            exhausted.Parameters.AddWithValue("workspace", workspaceId);
            exhausted.Parameters.AddWithValue("max", MaxAttempts);
            exhausted.Parameters.AddWithValue("limit", limit);
            await exhausted.ExecuteNonQueryAsync(cancellationToken);
        }

        var lease = Guid.NewGuid();
        await using var command = new NpgsqlCommand("""
            WITH candidates AS (
                SELECT event_id FROM chronicle_gate.outbox
                WHERE workspace_id=@workspace AND delivered_at IS NULL AND dead_at IS NULL
                    AND attempts < @max AND available_at <= statement_timestamp()
                    AND (lease_until IS NULL OR lease_until <= statement_timestamp())
                ORDER BY occurred_at,event_id LIMIT @limit FOR UPDATE SKIP LOCKED
            )
            UPDATE chronicle_gate.outbox o SET attempts=o.attempts+1,lease_token=@lease,
                lease_until=statement_timestamp()+make_interval(secs=>@leaseSeconds)
            FROM candidates WHERE o.workspace_id=@workspace AND o.event_id=candidates.event_id
            RETURNING o.event_id,o.event_kind,o.resource_id,o.correlation_id,o.causation_id,o.occurred_at,
                o.lease_token,o.lease_until,o.attempts,o.trace_parent
            """, connection, transaction);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("max", MaxAttempts);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("lease", lease);
        command.Parameters.AddWithValue("leaseSeconds", LeaseSeconds);
        var claims = new List<OutboxClaim>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var evt = new OutboxEvent(reader.GetGuid(0), Enum.Parse<OutboxEventKind>(reader.GetString(1)),
                reader.GetGuid(2), reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.GetFieldValue<DateTimeOffset>(5), reader.IsDBNull(9) ? null : reader.GetString(9));
            claims.Add(new OutboxClaim(evt, reader.GetGuid(6), reader.GetFieldValue<DateTimeOffset>(7), reader.GetInt32(8)));
        }
        return claims.OrderBy(x => x.Event.OccurredAt).ThenBy(x => x.Event.EventId).ToArray();
    }

    // A stale, foreign, expired or repeated acknowledgement changes no state.
    public Task<bool> AcknowledgeAsync(NpgsqlTransaction transaction, Guid eventId, Guid leaseToken,
        CancellationToken cancellationToken = default) =>
        CompleteAsync(transaction, eventId, leaseToken, null, cancellationToken);

    // Retry is delayed and terminal on the fifth claimed attempt.
    public Task<bool> RetryAsync(NpgsqlTransaction transaction, Guid eventId, Guid leaseToken, int delaySeconds,
        CancellationToken cancellationToken = default)
    {
        if (delaySeconds is < 1 or > MaxRetryDelaySeconds)
            throw new ArgumentOutOfRangeException(nameof(delaySeconds));
        return CompleteAsync(transaction, eventId, leaseToken, delaySeconds, cancellationToken);
    }

    private async Task<bool> CompleteAsync(NpgsqlTransaction transaction, Guid eventId, Guid leaseToken,
        int? retryDelay, CancellationToken cancellationToken)
    {
        if (eventId == Guid.Empty || leaseToken == Guid.Empty) return false;
        const string predicate = """
            WHERE workspace_id=@workspace AND event_id=@event AND lease_token=@lease
                AND delivered_at IS NULL AND dead_at IS NULL AND lease_until > statement_timestamp()
            """;
        var sql = retryDelay.HasValue
            ? """
                UPDATE chronicle_gate.outbox SET lease_token=NULL,lease_until=NULL,
                    dead_at=CASE WHEN attempts>=@max THEN statement_timestamp() ELSE NULL END,
                    available_at=statement_timestamp()+make_interval(secs=>@delay)
                """
            : """
                UPDATE chronicle_gate.outbox SET lease_token=NULL,lease_until=NULL,delivered_at=statement_timestamp()
                """;
        await using var command = new NpgsqlCommand(sql + "\n" + predicate, GetConnection(transaction), transaction);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("lease", leaseToken);
        if (retryDelay.HasValue)
        {
            command.Parameters.AddWithValue("max", MaxAttempts);
            command.Parameters.AddWithValue("delay", retryDelay.Value);
        }
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // A receiver records a receipt and its database-only effects in the same
    // caller transaction. A returned false means replay/no-op for that consumer.
    // The child trace is derived only from the persisted producer row in that same
    // workspace. The receipt key is also the observed causal event reference.
    public async Task<bool> TryRecordReceiptAsync(NpgsqlTransaction transaction, Guid eventId, string consumerKey,
        CancellationToken cancellationToken = default)
    {
        if (eventId == Guid.Empty) throw new ArgumentException("Event is required.", nameof(eventId));
        if (string.IsNullOrEmpty(consumerKey) || consumerKey.Length > 64 ||
            consumerKey.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or ':' or '-' or '_')))
            throw new ArgumentException("A bounded consumer key is required.", nameof(consumerKey));
        await using var command = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.outbox_receipts
                (workspace_id,event_id,consumer_key,consumer_trace_parent)
            VALUES (@workspace,@event,@consumer,(
                SELECT CASE WHEN trace_parent IS NULL THEN NULL ELSE
                    substring(trace_parent from 1 for 36) ||
                    CASE WHEN substring(trace_parent from 37 for 16) = @span THEN
                        substring(@span from 1 for 15) ||
                        CASE WHEN right(@span,1) = '1' THEN '2' ELSE '1' END
                    ELSE @span END ||
                    substring(trace_parent from 53 for 3) END
                FROM chronicle_gate.outbox
                WHERE workspace_id=@workspace AND event_id=@event
            ))
            ON CONFLICT (workspace_id,event_id,consumer_key) DO NOTHING
            """, GetConnection(transaction), transaction);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("consumer", consumerKey);
        // Canonical version-00 traceparent is constrained by OutboxTraceMigration.
        // Only a fresh local span is new; trace id and flags are copied unchanged.
        command.Parameters.AddWithValue("span", ActivitySpanId.CreateRandom().ToHexString());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static NpgsqlConnection GetConnection(NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return transaction.Connection ?? throw new InvalidOperationException("An active caller transaction is required.");
    }
}
