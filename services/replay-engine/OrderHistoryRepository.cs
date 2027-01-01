using System.Data;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using Npgsql;

namespace ChronicleGate.Replay;

/// <summary>
/// Internal historical observer for one registered synthetic order, scoped to an
/// already authorized workspace. Reads consistent committed receipts/outbox metadata,
/// never re-executes commands or stores effects. Not an authorization service.
/// </summary>
public sealed class OrderHistoryRepository(Guid authorizedWorkspaceId, NpgsqlDataSource source)
{
    private readonly Guid workspace = authorizedWorkspaceId != Guid.Empty
        ? authorizedWorkspaceId : throw new ArgumentException("Authorized workspace required.");
    private readonly NpgsqlDataSource database = source ?? throw new ArgumentNullException(nameof(source));

    public async Task<OrderReplayHistory?> ReadAsync(Guid orderId, CancellationToken ct = default)
    {
        if (orderId == Guid.Empty) throw new ArgumentException("Order required.", nameof(orderId));
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
            await readOnly.ExecuteNonQueryAsync(ct);

        var history = await ReadInTransactionAsync(workspace, orderId, tx, ct);
        await tx.CommitAsync(ct);
        return history;
    }

    // Gateway callers may hold current grant and live-session row locks in this
    // same repeatable-read snapshot. Only reads here; the caller owns commit.
    public static async Task<OrderReplayHistory?> ReadInTransactionAsync(Guid workspace, Guid orderId,
        NpgsqlTransaction tx, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if (workspace == Guid.Empty || orderId == Guid.Empty ||
            tx.IsolationLevel != IsolationLevel.RepeatableRead || tx.Connection is not NpgsqlConnection connection)
            throw new ArgumentException("Scoped repeatable-read transaction required.");

        NpgsqlCommand Query(string sql)
        {
            var q = new NpgsqlCommand(sql, connection, tx);
            q.Parameters.AddWithValue("w", workspace);
            q.Parameters.AddWithValue("order", orderId);
            return q;
        }

        ReplayOrderIdentity identity;
        SyntheticOrderState persistedState;
        int persistedAttempts;
        await using (var order = Query("""
            SELECT product_id, quantity, state, attempts FROM chronicle_gate.demo_orders
            WHERE workspace_id=@w AND order_id=@order
            """))
        await using (var row = await order.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return null;
            identity = new(workspace, orderId, row.GetGuid(0), row.GetInt32(1));
            persistedState = Enum.Parse<SyntheticOrderState>(row.GetString(2));
            persistedAttempts = row.GetInt32(3);
        }

        var steps = new List<RecordedAttempt>(SyntheticCommerce.MaxAttempts);
        await using (var receipt = Query("""
            SELECT r.attempt,r.is_retry,r.mode,r.outcome,r.operation_id,
                   o.event_id,o.correlation_id,o.causation_id,o.occurred_at
            FROM chronicle_gate.demo_payment_attempts r
            LEFT JOIN chronicle_gate.outbox o
              ON o.workspace_id=r.workspace_id AND o.event_id=r.operation_id
                 AND o.resource_id=r.order_id AND o.event_kind='StateChanged'
            WHERE r.workspace_id=@w AND r.order_id=@order
            ORDER BY r.attempt LIMIT 4
            """))
        await using (var row = await receipt.ExecuteReaderAsync(ct))
        {
            while (await row.ReadAsync(ct))
            {
                if (row.IsDBNull(5) || row.GetGuid(4) != row.GetGuid(5))
                    throw new InvalidOperationException("Missing matching committed state-change evidence.");
                steps.Add(new(row.GetInt32(0), row.GetBoolean(1),
                    Enum.Parse<FakePaymentMode>(row.GetString(2)),
                    Enum.Parse<SyntheticOrderState>(row.GetString(3)),
                    new(row.GetGuid(5), OutboxEventKind.StateChanged, orderId, row.GetGuid(6),
                        row.IsDBNull(7) ? null : row.GetGuid(7), row.GetFieldValue<DateTimeOffset>(8))));
            }
        }

        var history = SyntheticOrderReducer.Reconstruct(identity, steps);
        if (history.Latest.Attempt != persistedAttempts || history.Latest.State != persistedState)
            throw new InvalidOperationException("Recorded history does not match persisted current order state.");
        return history;
    }
}
