using System.Diagnostics;
using ChronicleGate.DeveloperSdk;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace ChronicleGate.Outbox.Tests;

public sealed class OutboxWorkerTests
{
    [Fact]
    public async Task RealBrokerAndConsolidatedPassesAreBoundedAndProjectOnlyOnce()
    {
        await using var pg = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await using var rabbit = new RabbitMqBuilder().WithImage("rabbitmq:4.1-management").Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await Task.WhenAll(pg.StartAsync(ct), rabbit.StartAsync(ct));
        var cs = pg.GetConnectionString();
        var broker = new Uri(rabbit.GetConnectionString());
        await using var tenant = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var migration = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await migration.GetService<IMigrator>().MigrateAsync("20261230000100_OutboxTrace", ct);

        await using var database = NpgsqlDataSource.Create(cs);
        await using var seed = await database.OpenConnectionAsync(ct);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B')
            """, seed))
        {
            cmd.Parameters.AddWithValue("a", a);
            cmd.Parameters.AddWithValue("b", b);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var brokerTrace = TraceEnvelope.Start(recorded: true);
        var consolidatedTrace = TraceEnvelope.Start();
        var one = new OutboxEvent(Guid.NewGuid(), OutboxEventKind.StateChanged, Guid.NewGuid(),
            brokerTrace.CorrelationId, null, new DateTimeOffset(2026,12,27,0,0,0,TimeSpan.Zero),
            brokerTrace.Headers()[TraceEnvelope.TraceParentHeader]);
        var two = one with { EventId = Guid.NewGuid(), OccurredAt = one.OccurredAt.AddSeconds(1) };
        var foreign = one with
        {
            Kind = OutboxEventKind.ScenarioCompleted,
            ResourceId = Guid.NewGuid(),
            CorrelationId = consolidatedTrace.CorrelationId,
            TraceParent = consolidatedTrace.Headers()[TraceEnvelope.TraceParentHeader]
        };
        await using (var tx = await seed.BeginTransactionAsync(ct))
        {
            Assert.True(await new TransactionalOutbox(a).AppendAsync(tx, one, ct));
            Assert.True(await new TransactionalOutbox(a).AppendAsync(tx, two, ct));
            Assert.True(await new TransactionalOutbox(b).AppendAsync(tx, foreign, ct));
            await tx.CommitAsync(ct);
        }

        // Insert a receipt for a traced event using the schema before consumer evidence.
        const string legacyConsumer = "legacy-projection";
        var legacyReceivedAt = one.OccurredAt.AddSeconds(2);
        await using (var legacy = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.outbox_receipts (workspace_id,event_id,consumer_key,received_at)
            VALUES (@workspace,@event,@consumer,@received)
            """, seed))
        {
            legacy.Parameters.AddWithValue("workspace", a);
            legacy.Parameters.AddWithValue("event", one.EventId);
            legacy.Parameters.AddWithValue("consumer", legacyConsumer);
            legacy.Parameters.AddWithValue("received", legacyReceivedAt);
            Assert.Equal(1, await legacy.ExecuteNonQueryAsync(ct));
        }
        await migration.Database.MigrateAsync(ct);

        async Task<(string? TraceParent, DateTimeOffset ReceivedAt)> ReadReceiptAsync(
            Guid workspace, Guid eventId, string consumerKey)
        {
            await using var command = new NpgsqlCommand("""
                SELECT consumer_trace_parent, received_at
                FROM chronicle_gate.outbox_receipts
                WHERE workspace_id=@workspace AND event_id=@event AND consumer_key=@consumer
                """, seed);
            command.Parameters.AddWithValue("workspace", workspace);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("consumer", consumerKey);
            await using var reader = await command.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1));
        }

        Assert.Equal(((string?)null, legacyReceivedAt), await ReadReceiptAsync(a, one.EventId, legacyConsumer));
        await using (var tx = await seed.BeginTransactionAsync(ct))
        {
            Assert.False(await new OutboxDispatch(a).TryRecordReceiptAsync(tx, one.EventId, legacyConsumer, ct));
            await tx.CommitAsync(ct);
        }
        Assert.Equal(((string?)null, legacyReceivedAt), await ReadReceiptAsync(a, one.EventId, legacyConsumer));

        var workerA = OutboxWorker.RabbitMq(a, database, broker);
        var workerB = OutboxWorker.Consolidated(b, database);
        Assert.Equal(OutboxWorkerMode.RabbitMq, workerA.Mode);
        Assert.Equal(OutboxWorkerMode.Consolidated, workerB.Mode);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => workerA.RunPassAsync(0, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => workerA.RunPassAsync(11, ct));
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workerA.RunPassAsync(1, cancelled.Token));
        }

        async Task<IReadOnlyDictionary<OutboxEventKind,long>> Read(Guid workspace)
        {
            await using var tx = await seed.BeginTransactionAsync(ct);
            var counts = await new OutboxEventCountProjection(workspace).ReadAsync(tx, ct);
            await tx.CommitAsync(ct);
            return counts;
        }

        var limited = await workerA.RunPassAsync(1, ct);
        Assert.Equal(new OutboxPassResult(1, 1, 1, 0, 0, 0, 0, OutboxPassStop.Limit), limited);
        Assert.Equal(1L, (await Read(a))[OutboxEventKind.StateChanged]);
        Assert.Empty(await Read(b));

        var rest = await workerA.RunPassAsync(2, ct);
        Assert.Equal(new OutboxPassResult(2, 1, 1, 0, 0, 0, 0, OutboxPassStop.Empty), rest);
        Assert.Equal(2L, (await Read(a))[OutboxEventKind.StateChanged]);
        await new RabbitMqOutboxTransport(a, broker).PublishAsync(one, ct);
        var duplicate = await workerA.RunPassAsync(2, ct);
        Assert.Equal(new OutboxPassResult(2, 0, 1, 0, 0, 0, 0, OutboxPassStop.Empty), duplicate);
        Assert.Equal(2L, (await Read(a))[OutboxEventKind.StateChanged]);
        Assert.Empty(await Read(b));

        // Force an actual projection failure only in the disposable test database.
        // The direct-mode receipt and projection must roll back; lease attempt persists.
        await using (var rename = new NpgsqlCommand("""
            ALTER TABLE chronicle_gate.outbox_event_counts RENAME TO temporarily_unavailable_counts
            """, seed))
            await rename.ExecuteNonQueryAsync(ct);
        var failed = await workerB.RunPassAsync(1, ct);
        Assert.Equal(new OutboxPassResult(1, 0, 0, 0, 1, 0, 0, OutboxPassStop.Failed), failed);
        await using (var restore = new NpgsqlCommand("""
            ALTER TABLE chronicle_gate.temporarily_unavailable_counts RENAME TO outbox_event_counts
            """, seed))
            await restore.ExecuteNonQueryAsync(ct);
        Assert.Empty(await Read(b));
        await using (var receipts = new NpgsqlCommand("""
            SELECT count(*) FROM chronicle_gate.outbox_receipts WHERE workspace_id=@b
            """, seed))
        {
            receipts.Parameters.AddWithValue("b", b);
            Assert.Equal(0L, (long)(await receipts.ExecuteScalarAsync(ct))!);
        }
        await using (var due = new NpgsqlCommand("""
            UPDATE chronicle_gate.outbox SET available_at=statement_timestamp()-interval '1 second'
            WHERE workspace_id=@b AND event_id=@event AND attempts=1 AND delivered_at IS NULL
              AND dead_at IS NULL AND lease_token IS NULL
            """, seed))
        {
            due.Parameters.AddWithValue("b", b);
            due.Parameters.AddWithValue("event", foreign.EventId);
            Assert.Equal(1, await due.ExecuteNonQueryAsync(ct));
        }
        var local = await workerB.RunPassAsync(2, ct);
        Assert.Equal(new OutboxPassResult(2, 0, 1, 0, 0, 0, 0, OutboxPassStop.Empty), local);
        Assert.Equal(1L, (await Read(b))[OutboxEventKind.ScenarioCompleted]);
        Assert.Equal(2L, (await Read(a))[OutboxEventKind.StateChanged]);

        // Both workspaces delivered the same event ID, each with its own producer context.
        var brokerReceipt = await ReadReceiptAsync(a, one.EventId, OutboxEventCountProjection.ConsumerKey);
        var localReceipt = await ReadReceiptAsync(b, foreign.EventId, OutboxEventCountProjection.ConsumerKey);
        Assert.True(ActivityContext.TryParse(brokerReceipt.TraceParent, null, out var brokerConsumer));
        Assert.True(ActivityContext.TryParse(localReceipt.TraceParent, null, out var localConsumer));
        Assert.Equal(brokerTrace.TraceId, brokerConsumer.TraceId);
        Assert.Equal(consolidatedTrace.TraceId, localConsumer.TraceId);
        Assert.NotEqual(brokerConsumer.TraceId, localConsumer.TraceId);
        Assert.NotEqual(default(ActivitySpanId), localConsumer.SpanId);
        Assert.NotEqual(consolidatedTrace.SpanId, localConsumer.SpanId);
        Assert.Equal(ActivityTraceFlags.None, localConsumer.TraceFlags);

        Assert.Equal(OutboxPassStop.Empty, (await workerB.RunPassAsync(1, ct)).Stop);
        await using (var final = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.outbox WHERE delivered_at IS NOT NULL),
                   (SELECT count(*) FROM chronicle_gate.outbox_receipts WHERE consumer_key='event-count-v1')
            """, seed))
        await using (var reader = await final.ExecuteReaderAsync(ct))
        {
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(3L, reader.GetInt64(0));
            Assert.Equal(3L, reader.GetInt64(1));
        }
    }
}
