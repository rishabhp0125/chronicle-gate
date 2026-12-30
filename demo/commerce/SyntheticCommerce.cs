using ChronicleGate.DeveloperSdk;
using ChronicleGate.Outbox;
using Npgsql;

namespace ChronicleGate.Demo.Commerce;

public enum FakePaymentMode { Available, Outage }
public enum SyntheticOrderState { Pending, Paid, SoldOut, Exhausted }

public sealed record SyntheticOrderCommand(Guid OrderId, Guid ProductId, int Quantity, Guid OperationId,
    Guid CorrelationId, Guid? CausationId, DateTimeOffset OccurredAt, FakePaymentMode Payment, TraceEnvelope? Trace = null);

public sealed record SyntheticOrderResult(Guid OrderId, SyntheticOrderState State, int Attempts, bool Replayed);

/// <summary>
/// Internal synthetic fixture service only: no payment instruments, money, external services, or network
/// side effects. The workspace must come from trusted authorization; the caller must enforce demo
/// session/rate limits and action permissions. Database access is isolated by explicit workspace keys.
/// </summary>
public sealed class SyntheticCommerce
{
    public const int MaxAttempts = 3;
    public const int MaxQuantity = 100;
    public const int MaxInitialStock = 1000;
    private readonly Guid workspace;
    private readonly NpgsqlDataSource source;

    public SyntheticCommerce(Guid authorizedWorkspaceId, NpgsqlDataSource source)
    {
        if (authorizedWorkspaceId == Guid.Empty) throw new ArgumentException("Workspace required.");
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        workspace = authorizedWorkspaceId;
    }

    // Trusted fixture setup only; never overwrite or restock existing inventory on a retry.
    public async Task<bool> SeedInventoryAsync(Guid product, int initialStock, CancellationToken cancellationToken = default)
    {
        if (product == Guid.Empty || initialStock is < 0 or > MaxInitialStock)
            throw new ArgumentException("Invalid synthetic inventory.");
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.demo_inventory (workspace_id,product_id,remaining)
            VALUES (@workspace,@product,@stock) ON CONFLICT (workspace_id,product_id) DO NOTHING
            """, connection);
        command.Parameters.AddWithValue("workspace", workspace);
        command.Parameters.AddWithValue("product", product);
        command.Parameters.AddWithValue("stock", initialStock);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<int?> ReadStockAsync(Guid product, CancellationToken cancellationToken = default)
    {
        if (product == Guid.Empty) throw new ArgumentException("Product required.");
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT remaining FROM chronicle_gate.demo_inventory WHERE workspace_id=@workspace AND product_id=@product
            """, connection);
        command.Parameters.AddWithValue("workspace", workspace);
        command.Parameters.AddWithValue("product", product);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is int stock ? stock : null;
    }

    // Re-delivery of an order, even with a new operation ID, never starts an additional payment.
    public Task<SyntheticOrderResult> PlaceAsync(SyntheticOrderCommand command, CancellationToken cancellationToken = default) =>
        ApplyAsync(command, false, cancellationToken);

    // Only a trusted controller can explicitly drive a retry of a pending order.
    public Task<SyntheticOrderResult> RetryAsync(SyntheticOrderCommand command, CancellationToken cancellationToken = default) =>
        ApplyAsync(command, true, cancellationToken);

    private async Task<SyntheticOrderResult> ApplyAsync(SyntheticOrderCommand value, bool retry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.OrderId == Guid.Empty || value.ProductId == Guid.Empty || value.OperationId == Guid.Empty ||
            value.CorrelationId == Guid.Empty || value.CausationId == Guid.Empty || value.OccurredAt == default ||
            value.Quantity is < 1 or > MaxQuantity || !Enum.IsDefined(value.Payment))
            throw new ArgumentException("Invalid synthetic order command.");
        // No incoming raw headers. The trusted caller supplies an SDK envelope; reject
        // mismatched references before any transaction or idempotent early return.
        if (value.Trace is { } trace &&
            (trace.CorrelationId != value.CorrelationId || trace.CausationId != value.CausationId))
            throw new ArgumentException("Synthetic trace references do not match the command.");

        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        NpgsqlCommand Build(string sql)
        {
            var cmd = new NpgsqlCommand(sql, connection, tx);
            cmd.Parameters.AddWithValue("workspace", workspace);
            cmd.Parameters.AddWithValue("order", value.OrderId);
            return cmd;
        }

        // Insert first and acquire the row lock before evaluating prior attempts. A composite FK
        // prohibits orders for other-workspace stock. Missing inventory fails with no mutation.
        if (!retry)
        {
            await using var insert = Build("""
                INSERT INTO chronicle_gate.demo_orders(workspace_id,order_id,product_id,quantity,state,attempts)
                SELECT @workspace,@order,@product,@quantity,'Pending',0
                FROM chronicle_gate.demo_inventory WHERE workspace_id=@workspace AND product_id=@product
                ON CONFLICT (workspace_id,order_id) DO NOTHING
                """);
            insert.Parameters.AddWithValue("product", value.ProductId);
            insert.Parameters.AddWithValue("quantity", value.Quantity);
            await insert.ExecuteNonQueryAsync(ct);
        }

        SyntheticOrderState state;
        int attempts;
        await using (var select = Build("""
            SELECT product_id,quantity,state,attempts FROM chronicle_gate.demo_orders
            WHERE workspace_id=@workspace AND order_id=@order FOR UPDATE
            """))
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Synthetic order or product unavailable.");
            if (reader.GetGuid(0) != value.ProductId || reader.GetInt32(1) != value.Quantity)
                throw new InvalidOperationException("Synthetic order ID conflicts with immutable inputs.");
            state = Enum.Parse<SyntheticOrderState>(reader.GetString(2));
            attempts = reader.GetInt32(3);
        }

        // Exact effectful operation retries return the original outcome, even after later recovery.
        // A repeated operation may carry new transport timestamps; its original event stays immutable.
        SyntheticOrderResult? replay = null;
        await using (var prior = Build("""
            SELECT order_id,mode,is_retry,outcome,attempt FROM chronicle_gate.demo_payment_attempts
            WHERE workspace_id=@workspace AND operation_id=@operation
            """))
        {
            prior.Parameters.AddWithValue("operation", value.OperationId);
            await using var reader = await prior.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetGuid(0) != value.OrderId || reader.GetString(1) != value.Payment.ToString() ||
                    reader.GetBoolean(2) != retry)
                    throw new InvalidOperationException("Synthetic operation ID conflicts with prior attempt.");
                replay = new(value.OrderId, Enum.Parse<SyntheticOrderState>(reader.GetString(3)), reader.GetInt32(4), true);
            }
        }
        if (replay is not null)
        {
            await tx.CommitAsync(ct);
            return replay;
        }

        if (state != SyntheticOrderState.Pending || (!retry && attempts != 0))
        {
            await tx.CommitAsync(ct);
            return new(value.OrderId, state, attempts, true);
        }
        if (retry && attempts == 0) throw new InvalidOperationException("No prior payment attempt.");

        attempts++;
        if (value.Payment == FakePaymentMode.Outage)
            state = attempts == MaxAttempts ? SyntheticOrderState.Exhausted : SyntheticOrderState.Pending;
        else
        {
            // Atomic conditional update also serializes different orders for the same SKU.
            // The fake payment succeeds only when the stock decrement succeeds.
            await using var reserve = new NpgsqlCommand("""
                UPDATE chronicle_gate.demo_inventory SET remaining=remaining-@quantity
                WHERE workspace_id=@workspace AND product_id=@product AND remaining>=@quantity
                """, connection, tx);
            reserve.Parameters.AddWithValue("workspace", workspace);
            reserve.Parameters.AddWithValue("product", value.ProductId);
            reserve.Parameters.AddWithValue("quantity", value.Quantity);
            state = await reserve.ExecuteNonQueryAsync(ct) == 1 ? SyntheticOrderState.Paid : SyntheticOrderState.SoldOut;
        }

        await using (var update = Build("""
            UPDATE chronicle_gate.demo_orders SET state=@state,attempts=@attempt
            WHERE workspace_id=@workspace AND order_id=@order
            """))
        {
            update.Parameters.AddWithValue("state", state.ToString());
            update.Parameters.AddWithValue("attempt", attempts);
            await update.ExecuteNonQueryAsync(ct);
        }
        await using (var receipt = Build("""
            INSERT INTO chronicle_gate.demo_payment_attempts
            (workspace_id,operation_id,order_id,attempt,mode,is_retry,outcome)
            VALUES (@workspace,@operation,@order,@attempt,@mode,@retry,@state)
            """))
        {
            receipt.Parameters.AddWithValue("operation", value.OperationId);
            receipt.Parameters.AddWithValue("attempt", attempts);
            receipt.Parameters.AddWithValue("mode", value.Payment.ToString());
            receipt.Parameters.AddWithValue("retry", retry);
            receipt.Parameters.AddWithValue("state", state.ToString());
            await receipt.ExecuteNonQueryAsync(ct);
        }
        // No raw customer, inventory, or payment payload in event. All state, attempt,
        // and outbox writes share this transaction; a conflict rolls all of them back.
        var appended = await new TransactionalOutbox(workspace).AppendAsync(tx,
            new OutboxEvent(value.OperationId, OutboxEventKind.StateChanged, value.OrderId,
                value.CorrelationId, value.CausationId, value.OccurredAt,
                value.Trace?.Headers()[TraceEnvelope.TraceParentHeader]), ct);
        if (!appended) throw new InvalidOperationException("Synthetic event already exists without its receipt.");
        await tx.CommitAsync(ct);
        return new(value.OrderId, state, attempts, false);
    }
}
