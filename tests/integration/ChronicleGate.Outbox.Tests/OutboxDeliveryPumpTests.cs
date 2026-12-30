using System.Diagnostics;
using ChronicleGate.DeveloperSdk;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace ChronicleGate.Outbox.Tests;

public sealed class OutboxDeliveryPumpTests
{
    [Fact]
    public async Task RealPostgresAndBrokerDispatchRetryAndReceiptAreWorkspaceScoped()
    {
        await using var postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await using var rabbit = new RabbitMqBuilder().WithImage("rabbitmq:4.1-management").Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await Task.WhenAll(postgres.StartAsync(ct), rabbit.StartAsync(ct));
        var cs = postgres.GetConnectionString();
        var endpoint = new Uri(rabbit.GetConnectionString());

        await using var tenant = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var migration = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync(ct);

        await using var source = NpgsqlDataSource.Create(cs);
        await using var seed = await source.OpenConnectionAsync(ct);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var precedingEventId = Guid.NewGuid();
        var producer = TraceEnvelope.Start(recorded: true).Child(precedingEventId);
        var value = new OutboxEvent(Guid.NewGuid(), OutboxEventKind.StateChanged, Guid.NewGuid(),
            producer.CorrelationId, precedingEventId, new DateTimeOffset(2026,12,27,0,0,0,TimeSpan.Zero),
            producer.Headers()[TraceEnvelope.TraceParentHeader]);
        var other = value with { ResourceId = Guid.NewGuid(), CausationId = null, TraceParent = null };
        await using (var setup = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            CREATE TABLE test_effects (workspace_id uuid,event_id uuid,resource_id uuid,
                PRIMARY KEY (workspace_id,event_id));
            """, seed))
        {
            setup.Parameters.AddWithValue("a", a);
            setup.Parameters.AddWithValue("b", b);
            await setup.ExecuteNonQueryAsync(ct);
        }
        await using (var tx = await seed.BeginTransactionAsync(ct))
        {
            Assert.True(await new TransactionalOutbox(a).AppendAsync(tx, value, ct));
            Assert.True(await new TransactionalOutbox(b).AppendAsync(tx, other, ct));
            await tx.CommitAsync(ct);
        }

        var pumpA = new OutboxDeliveryPump(a, source, endpoint);
        var pumpB = new OutboxDeliveryPump(b, source, endpoint);
        var transportA = new RabbitMqOutboxTransport(a, endpoint);
        var transportB = new RabbitMqOutboxTransport(b, endpoint);

        // An incompatible broker queue declaration is a real broker-side publish failure.
        // Only the disposable test queue is touched. No live endpoint is contacted.
        var factory = new ConnectionFactory { Uri = endpoint };
        await using (var connection = await factory.CreateConnectionAsync(cancellationToken: ct))
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: ct))
        {
            await channel.QueueDeclareAsync(transportA.QueueName, durable: false, exclusive: false,
                autoDelete: false, arguments: null, cancellationToken: ct);
            Assert.Equal(DispatchResult.RetryScheduled, await pumpA.DispatchOneAsync(ct));
            await channel.QueueDeleteAsync(transportA.QueueName, ifUnused: false, ifEmpty: false, cancellationToken: ct);
        }
        // Assert the failure persisted retry state, then set a deterministic future fixture
        // deadline before checking that it cannot be reclaimed (avoid wall-clock races).
        await using (var pending = new NpgsqlCommand("""
            UPDATE chronicle_gate.outbox SET available_at=statement_timestamp()+interval '1 hour'
            WHERE workspace_id=@a AND event_id=@event AND delivered_at IS NULL
              AND dead_at IS NULL AND attempts=1 AND lease_token IS NULL
            """, seed))
        {
            pending.Parameters.AddWithValue("a", a);
            pending.Parameters.AddWithValue("event", value.EventId);
            Assert.Equal(1, await pending.ExecuteNonQueryAsync(ct));
        }
        Assert.Equal(DispatchResult.Empty, await pumpA.DispatchOneAsync(ct));
        // Advance only our disposable fixture's retry deadline; no sleeps required.
        await using (var due = new NpgsqlCommand("""
            UPDATE chronicle_gate.outbox SET available_at=statement_timestamp()-interval '1 second'
            WHERE workspace_id=@a AND event_id=@event AND delivered_at IS NULL AND attempts=1
            """, seed))
        {
            due.Parameters.AddWithValue("a", a);
            due.Parameters.AddWithValue("event", value.EventId);
            Assert.Equal(1, await due.ExecuteNonQueryAsync(ct));
        }
        Assert.Equal(DispatchResult.Published, await pumpA.DispatchOneAsync(ct));
        Assert.Equal(DispatchResult.Empty, await pumpA.DispatchOneAsync(ct));
        await using (var delivered = new NpgsqlCommand("""
            SELECT count(*)::int FROM chronicle_gate.outbox WHERE workspace_id=@a
              AND event_id=@event AND delivered_at IS NOT NULL AND attempts=2
              AND lease_token IS NULL
            """, seed))
        {
            delivered.Parameters.AddWithValue("a", a);
            delivered.Parameters.AddWithValue("event", value.EventId);
            Assert.Equal(1, (int)(await delivered.ExecuteScalarAsync(ct))!);
        }

        async Task Effect(NpgsqlTransaction tx, Guid workspace, OutboxEvent ev, CancellationToken token)
        {
            await using var insert = new NpgsqlCommand("INSERT INTO test_effects VALUES (@w,@e,@r)",
                tx.Connection!, tx);
            insert.Parameters.AddWithValue("w", workspace);
            insert.Parameters.AddWithValue("e", ev.EventId);
            insert.Parameters.AddWithValue("r", ev.ResourceId);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(token));
        }

        async Task<int> CountAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, seed);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        }

        async Task<(string? TraceParent, DateTimeOffset ReceivedAt)> ReadReceiptAsync(
            Guid workspace, OutboxEvent ev)
        {
            await using var command = new NpgsqlCommand("""
                SELECT r.consumer_trace_parent, r.received_at, r.event_id,
                       o.trace_parent, o.correlation_id, o.causation_id
                FROM chronicle_gate.outbox_receipts r
                JOIN chronicle_gate.outbox o USING (workspace_id, event_id)
                WHERE r.workspace_id=@workspace AND r.event_id=@event AND r.consumer_key='projection'
                """, seed);
            command.Parameters.AddWithValue("workspace", workspace);
            command.Parameters.AddWithValue("event", ev.EventId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            var receipt = (reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.GetFieldValue<DateTimeOffset>(1));
            Assert.Equal(ev.EventId, reader.GetGuid(2)); // Consumer causation reference.
            Assert.Equal(ev.TraceParent, reader.IsDBNull(3) ? null : reader.GetString(3));
            Assert.Equal(ev.CorrelationId, reader.GetGuid(4));
            Assert.Equal(ev.CausationId, reader.IsDBNull(5) ? (Guid?)null : reader.GetGuid(5));
            Assert.False(await reader.ReadAsync(ct));
            return receipt;
        }

        // Event ID receipt and effect roll back together on failure, so broker redelivery
        // can execute precisely one durable database effect when the next invocation succeeds.
        await Assert.ThrowsAsync<InvalidOperationException>(() => pumpA.ConsumeOneAsync("projection",
            async (tx, workspace, ev, token) =>
            {
                Assert.Equal(a, workspace);
                Assert.Equal(value, ev);
                await Effect(tx, workspace, ev, token);
                throw new InvalidOperationException("Synthetic fixture effect failure");
            }, ct));
        Assert.Equal(0, await CountAsync("SELECT count(*)::int FROM test_effects"));
        Assert.Equal(0, await CountAsync("SELECT count(*)::int FROM chronicle_gate.outbox_receipts"));
        Assert.Equal(BrokerDeliveryResult.Delivered, await pumpA.ConsumeOneAsync("projection",
            async (tx, workspace, ev, token) =>
            {
                Assert.Equal(a, workspace);
                Assert.Equal(value, ev);
                Assert.True(ev.TryContinueTrace(out var child));
                Assert.NotNull(child);
                Assert.Equal(producer.TraceId, child.TraceId);
                Assert.Equal(producer.SpanId, child.ParentSpanId.GetValueOrDefault());
                Assert.NotEqual(producer.SpanId, child.SpanId);
                Assert.True(child.Recorded);
                var headers = child.Headers();
                Assert.Equal(value.CorrelationId.ToString("D"), headers[TraceEnvelope.CorrelationHeader]);
                Assert.Equal(value.EventId.ToString("D"), headers[TraceEnvelope.CausationHeader]);
                await Effect(tx, workspace, ev, token);
            }, ct));
        var firstReceipt = await ReadReceiptAsync(a, value);
        Assert.True(ActivityContext.TryParse(firstReceipt.TraceParent, null, out var consumer));
        Assert.Equal(producer.TraceId, consumer.TraceId);
        Assert.NotEqual(default(ActivitySpanId), consumer.SpanId);
        Assert.NotEqual(producer.SpanId, consumer.SpanId);
        Assert.Equal(ActivityTraceFlags.Recorded, consumer.TraceFlags);

        await transportA.PublishAsync(value, ct);
        Assert.Equal(BrokerDeliveryResult.Delivered, await pumpA.ConsumeOneAsync("projection",
            (_, _, _, _) => throw new InvalidOperationException("Duplicate must not run effect"), ct));
        Assert.Equal(firstReceipt, await ReadReceiptAsync(a, value));

        // Change only the producer span in a well-formed traceparent on the same persisted
        // event. A fresh consumer key makes any receipt or effect for the forgery observable.
        var forged = value with
        {
            TraceParent = producer.Child(value.EventId).Headers()[TraceEnvelope.TraceParentHeader]
        };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            transportA.PublishAsync(value with { TraceParent = "arbitrary baggage" }, ct));
        await transportA.PublishAsync(forged, ct);
        Assert.Equal(BrokerDeliveryResult.Rejected, await pumpA.ConsumeOneAsync("other-projection",
            (_, _, _, _) => throw new InvalidOperationException("Forged parent must not run effect"), ct));
        await transportA.PublishAsync(forged, ct);
        Assert.Equal(BrokerDeliveryResult.Rejected, await pumpA.ConsumeOneAsync("projection",
            (_, _, _, _) => throw new InvalidOperationException("Forged duplicate must not run effect"), ct));
        Assert.Equal(1, await CountAsync("SELECT count(*)::int FROM chronicle_gate.outbox_receipts"));
        Assert.Equal(firstReceipt, await ReadReceiptAsync(a, value));

        // Verify that workspace and event identity are checked against persisted metadata.
        await transportB.PublishAsync(value, ct);
        Assert.Equal(BrokerDeliveryResult.Rejected, await pumpB.ConsumeOneAsync("projection",
            (_, _, _, _) => throw new InvalidOperationException("Mismatched metadata must not run effect"), ct));
        await transportA.PublishAsync(value with { EventId = Guid.NewGuid() }, ct);
        Assert.Equal(BrokerDeliveryResult.Rejected, await pumpA.ConsumeOneAsync("projection",
            (_, _, _, _) => throw new InvalidOperationException("Unknown event must not run effect"), ct));
        Assert.Equal(1, await CountAsync("SELECT count(*)::int FROM test_effects"));

        Assert.Equal(DispatchResult.Published, await pumpB.DispatchOneAsync(ct));
        Assert.Equal(BrokerDeliveryResult.Delivered, await pumpB.ConsumeOneAsync("projection",
            async (tx, workspace, ev, token) =>
            {
                Assert.Equal(b, workspace);
                Assert.Equal(other, ev);
                Assert.False(ev.TryContinueTrace(out var child));
                Assert.Null(child);
                await Effect(tx, workspace, ev, token);
            }, ct));
        Assert.Equal(2, await CountAsync("SELECT count(*)::int FROM test_effects"));
        Assert.Equal(2, await CountAsync("SELECT count(*)::int FROM chronicle_gate.outbox_receipts"));
        Assert.Null((await ReadReceiptAsync(b, other)).TraceParent);
        Assert.Equal(firstReceipt, await ReadReceiptAsync(a, value));
        Assert.Equal(BrokerDeliveryResult.Empty, await pumpA.ConsumeOneAsync("projection", Effect, ct));
        Assert.Equal(BrokerDeliveryResult.Empty, await pumpB.ConsumeOneAsync("projection", Effect, ct));

        await Assert.ThrowsAsync<ArgumentException>(() => pumpA.ConsumeOneAsync("invalid key", Effect, ct));
    }
}
