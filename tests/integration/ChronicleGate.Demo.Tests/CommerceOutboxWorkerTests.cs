using System.Diagnostics;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace ChronicleGate.Demo.Tests;

// CI supplies locally built images from the runtime Dockerfile definitions. The pinned upstream images
// are available for disposable local runs without needing a provider account.
internal static class CommerceTestImages
{
    internal static string Postgres =>
        Environment.GetEnvironmentVariable("CG_TEST_POSTGRES_IMAGE") ?? "postgres:17.12-alpine3.25";

    internal static string RabbitMq =>
        Environment.GetEnvironmentVariable("CG_TEST_RABBITMQ_IMAGE") ?? "rabbitmq:4.3.9-alpine";
}

public sealed class CommerceOutboxWorkerTests
{
    [Fact]
    public async Task CommerceOutageEventsReachScopedRegisteredProjectionInBothModes()
    {
        await using var pg = new PostgreSqlBuilder().WithImage(CommerceTestImages.Postgres).Build();
        await using var rabbit = new RabbitMqBuilder().WithImage(CommerceTestImages.RabbitMq).Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await Task.WhenAll(pg.StartAsync(ct), rabbit.StartAsync(ct));
        var cs = pg.GetConnectionString();
        var broker = new Uri(rabbit.GetConnectionString());
        await using var tenant = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var outbox = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await outbox.Database.MigrateAsync(ct);
        await using var commerce = new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(cs));
        await commerce.Database.MigrateAsync(ct);

        await using var source = NpgsqlDataSource.Create(cs);
        await using var connection = await source.OpenConnectionAsync(ct);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'Synthetic broker'),(@b,'Synthetic consolidated')
            """, connection))
        {
            seed.Parameters.AddWithValue("a", a);
            seed.Parameters.AddWithValue("b", b);
            Assert.Equal(2, await seed.ExecuteNonQueryAsync(ct));
        }

        // One real commerce workflow in each authorized workspace. Identical logical
        // runs produce independent scoped references; no fabricated outbox rows.
        var run = Guid.NewGuid();
        var brokerRun = await new SyntheticScenarioController(a, source)
            .RunAsync(run, SyntheticCommerceScenario.PaymentOutage, ct);
        var localRun = await new SyntheticScenarioController(b, source)
            .RunAsync(run, SyntheticCommerceScenario.PaymentOutage, ct);
        Assert.True(brokerRun.Passed);
        Assert.True(localRun.Passed);
        Assert.NotEqual(brokerRun.ProductId, localRun.ProductId);
        Assert.Equal(brokerRun.Steps.Select(s => (s.Name, s.Outcome.State, s.Outcome.Attempts, s.Outcome.Replayed, s.Stock)),
            localRun.Steps.Select(s => (s.Name, s.Outcome.State, s.Outcome.Attempts, s.Outcome.Replayed, s.Stock)));

        async Task<IReadOnlyList<OutboxEvent>> Events(Guid workspace)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            var result = await new TransactionalOutbox(workspace).ReadBatchAsync(tx, 10, ct);
            await tx.CommitAsync(ct);
            return result;
        }

        async Task<IReadOnlyDictionary<OutboxEventKind, long>> Projection(Guid workspace)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            var result = await new OutboxEventCountProjection(workspace).ReadAsync(tx, ct);
            await tx.CommitAsync(ct);
            return result;
        }

        async Task<(long Delivered, long Receipts, long Unsuccessful)> DeliveryState(Guid workspace)
        {
            await using var query = new NpgsqlCommand("""
                SELECT
                   (SELECT count(*) FROM chronicle_gate.outbox
                    WHERE workspace_id=@workspace AND delivered_at IS NOT NULL),
                   (SELECT count(*) FROM chronicle_gate.outbox_receipts
                    WHERE workspace_id=@workspace AND consumer_key=@consumer),
                   (SELECT count(*) FROM chronicle_gate.outbox
                    WHERE workspace_id=@workspace AND (dead_at IS NOT NULL OR lease_token IS NOT NULL))
                """, connection);
            query.Parameters.AddWithValue("workspace", workspace);
            query.Parameters.AddWithValue("consumer", OutboxEventCountProjection.ConsumerKey);
            await using var reader = await query.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }

        async Task<(string TraceParent, DateTimeOffset ReceivedAt)> Receipt(Guid workspace, OutboxEvent value)
        {
            await using var query = new NpgsqlCommand("""
                SELECT consumer_trace_parent, received_at FROM chronicle_gate.outbox_receipts
                WHERE workspace_id=@workspace AND event_id=@event AND consumer_key=@consumer
                """, connection);
            query.Parameters.AddWithValue("workspace", workspace);
            query.Parameters.AddWithValue("event", value.EventId);
            query.Parameters.AddWithValue("consumer", OutboxEventCountProjection.ConsumerKey);
            await using var reader = await query.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.False(reader.IsDBNull(0));
            var traceParent = reader.GetString(0);
            var receivedAt = reader.GetFieldValue<DateTimeOffset>(1);
            Assert.False(await reader.ReadAsync(ct));
            Assert.True(ActivityContext.TryParse(value.TraceParent, null, out var producer));
            Assert.True(ActivityContext.TryParse(traceParent, null, out var consumer));
            Assert.Equal(producer.TraceId, consumer.TraceId);
            Assert.NotEqual(producer.SpanId, consumer.SpanId);
            Assert.NotEqual(default(ActivitySpanId), consumer.SpanId);
            Assert.Equal(ActivityTraceFlags.Recorded, consumer.TraceFlags);
            return (traceParent, receivedAt);
        }

        var eventsA = await Events(a);
        var eventsB = await Events(b);
        // Five actual committed effects: recovery (2) and exhaustion (3).
        Assert.Equal(5, eventsA.Count);
        Assert.Equal(5, eventsB.Count);
        Assert.All(eventsA.Concat(eventsB), e => Assert.Equal(OutboxEventKind.StateChanged, e.Kind));
        Assert.Empty(eventsA.Select(e => e.EventId).Intersect(eventsB.Select(e => e.EventId)));
        Assert.Empty(await Projection(a));
        Assert.Empty(await Projection(b));
        Assert.Equal((0L, 0L, 0L), await DeliveryState(a));
        Assert.Equal((0L, 0L, 0L), await DeliveryState(b));

        var workerA = OutboxWorker.RabbitMq(a, source, broker);
        var workerB = OutboxWorker.Consolidated(b, source);

        Assert.Equal(new OutboxPassResult(1, 1, 1, 0, 0, 0, 0, OutboxPassStop.Limit),
            await workerA.RunPassAsync(1, ct));
        Assert.Equal(1L, (await Projection(a))[OutboxEventKind.StateChanged]);
        Assert.Equal((1L, 1L, 0L), await DeliveryState(a));
        Assert.Empty(await Projection(b));
        Assert.Equal((0L, 0L, 0L), await DeliveryState(b));

        Assert.Equal(new OutboxPassResult(5, 4, 4, 0, 0, 0, 0, OutboxPassStop.Empty),
            await workerA.RunPassAsync(5, ct));
        var receiptsA = new Dictionary<Guid, (string TraceParent, DateTimeOffset ReceivedAt)>();
        foreach (var value in eventsA)
            receiptsA.Add(value.EventId, await Receipt(a, value));

        // Redelivery must acknowledge without changing the persisted first receipt
        // (trace and time) or aggregate. Foreign metadata on this queue is rejected.
        var transport = new RabbitMqOutboxTransport(a, broker);
        await transport.PublishAsync(eventsA[0], ct);
        Assert.Equal(new OutboxPassResult(2, 0, 1, 0, 0, 0, 0, OutboxPassStop.Empty),
            await workerA.RunPassAsync(2, ct));
        await transport.PublishAsync(eventsB[0], ct);
        Assert.Equal(new OutboxPassResult(2, 0, 0, 1, 0, 0, 0, OutboxPassStop.Empty),
            await workerA.RunPassAsync(2, ct));
        foreach (var value in eventsA)
            Assert.Equal(receiptsA[value.EventId], await Receipt(a, value));
        Assert.Equal((5L, 5L, 0L), await DeliveryState(a));
        Assert.Equal(5L, (await Projection(a))[OutboxEventKind.StateChanged]);
        Assert.Equal((0L, 0L, 0L), await DeliveryState(b));
        Assert.Empty(await Projection(b));

        // A real scheduler pass uses the fixed two-workspace registry; A is drained,
        // while B commits one registered effect without broker traffic.
        var schedule = new OutboxSchedule(new IOutboxPassWorker[] { workerA, workerB });
        Assert.Equal(new OutboxScheduleResult(1, 2, 0, OutboxScheduleStop.Completed),
            await schedule.RunAsync(1, 1, ct));
        Assert.Equal((5L, 5L, 0L), await DeliveryState(a));
        Assert.Equal((1L, 1L, 0L), await DeliveryState(b));
        Assert.Equal(1L, (await Projection(b))[OutboxEventKind.StateChanged]);
        Assert.Equal(new OutboxPassResult(5, 0, 4, 0, 0, 0, 0, OutboxPassStop.Empty),
            await workerB.RunPassAsync(5, ct));
        var receiptsB = new Dictionary<Guid, (string TraceParent, DateTimeOffset ReceivedAt)>();
        foreach (var value in eventsB)
            receiptsB.Add(value.EventId, await Receipt(b, value));

        Assert.Equal(new OutboxPassResult(1, 0, 0, 0, 0, 0, 0, OutboxPassStop.Empty),
            await workerA.RunPassAsync(1, ct));
        Assert.Equal(new OutboxPassResult(1, 0, 0, 0, 0, 0, 0, OutboxPassStop.Empty),
            await workerB.RunPassAsync(1, ct));

        // Repeated empty passes cannot change metadata or registered projection.
        foreach (var value in eventsA)
            Assert.Equal(receiptsA[value.EventId], await Receipt(a, value));
        foreach (var value in eventsB)
            Assert.Equal(receiptsB[value.EventId], await Receipt(b, value));
        Assert.Equal((5L, 5L, 0L), await DeliveryState(a));
        Assert.Equal((5L, 5L, 0L), await DeliveryState(b));
        Assert.Equal(5L, Assert.Single(await Projection(a)).Value);
        Assert.Equal(5L, Assert.Single(await Projection(b)).Value);
        Assert.Equal(3, await new SyntheticCommerce(a, source).ReadStockAsync(brokerRun.ProductId, ct));
        Assert.Equal(3, await new SyntheticCommerce(b, source).ReadStockAsync(localRun.ProductId, ct));
        Assert.Null(await new SyntheticCommerce(a, source).ReadStockAsync(localRun.ProductId, ct));
        Assert.Null(await new SyntheticCommerce(b, source).ReadStockAsync(brokerRun.ProductId, ct));
    }
}
