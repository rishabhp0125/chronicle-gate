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

public sealed class SyntheticScenarioControllerTests
{
    [Fact]
    public async Task RealPostgresScenariosVerifyBoundedWorkspaceFixturesAndBrokerTraceContinuation()
    {
        await using var postgres = new PostgreSqlBuilder().WithImage(CommerceTestImages.Postgres).Build();
        await using var rabbit = new RabbitMqBuilder().WithImage(CommerceTestImages.RabbitMq).Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await Task.WhenAll(postgres.StartAsync(ct), rabbit.StartAsync(ct));
        var cs = postgres.GetConnectionString();
        var endpoint = new Uri(rabbit.GetConnectionString());
        await using var tenant = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var outbox = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await outbox.Database.MigrateAsync(ct);
        await using var migration = new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync(ct);
        await using var source = NpgsqlDataSource.Create(cs);
        await using var setup = await source.OpenConnectionAsync(ct);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'Scenario A'),(@b,'Scenario B');", setup))
        {
            seed.Parameters.AddWithValue("a", a);
            seed.Parameters.AddWithValue("b", b);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var first = new SyntheticScenarioController(a, source);
        var second = new SyntheticScenarioController(b, source);
        var run = Guid.NewGuid();

        var duplicate = await first.RunAsync(run, SyntheticCommerceScenario.DuplicateOrder, ct);
        Assert.True(duplicate.Passed, string.Join("; ", duplicate.Assertions.Where(x => !x.Passed)));
        Assert.Equal(3, duplicate.Steps.Count);
        Assert.All(duplicate.Steps, x => Assert.Equal(3, x.Stock));
        Assert.Equal(1, duplicate.Steps[0].Outcome.Attempts);
        Assert.True(duplicate.Steps[1].Outcome.Replayed);
        Assert.True(duplicate.Steps[2].Outcome.Replayed);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            first.RunAsync(run, SyntheticCommerceScenario.DuplicateOrder, ct));

        var outage = await first.RunAsync(run, SyntheticCommerceScenario.PaymentOutage, ct);
        Assert.True(outage.Passed, string.Join("; ", outage.Assertions.Where(x => !x.Passed)));
        Assert.Equal(7, outage.Steps.Count);
        Assert.Equal(SyntheticOrderState.Pending, outage.Steps[0].Outcome.State);
        Assert.Equal(5, outage.Steps[0].Stock);
        Assert.Equal(SyntheticOrderState.Paid, outage.Steps[1].Outcome.State);
        Assert.Equal(3, outage.Steps[1].Stock);
        Assert.Equal(SyntheticOrderState.Exhausted, outage.Steps[^1].Outcome.State);
        Assert.Equal(3, outage.Steps[^1].Outcome.Attempts);
        Assert.Equal(3, outage.Steps[^1].Stock);
        Assert.NotEqual(duplicate.ProductId, outage.ProductId);

        var other = await second.RunAsync(run, SyntheticCommerceScenario.DuplicateOrder, ct);
        var fresh = await first.RunAsync(Guid.NewGuid(), SyntheticCommerceScenario.DuplicateOrder, ct);
        Assert.True(other.Passed);
        Assert.True(fresh.Passed);
        Assert.NotEqual(duplicate.ProductId, other.ProductId);
        Assert.NotEqual(duplicate.ProductId, fresh.ProductId);
        Assert.Null(await new SyntheticCommerce(b, source).ReadStockAsync(duplicate.ProductId, ct));
        Assert.Equal(3, await new SyntheticCommerce(a, source).ReadStockAsync(duplicate.ProductId, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => first.RunAsync(Guid.Empty, SyntheticCommerceScenario.DuplicateOrder, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => first.RunAsync(run, (SyntheticCommerceScenario)999, ct));
        Assert.Throws<ArgumentException>(() => new SyntheticScenarioController(Guid.Empty, source));

        // Independent actual database counts: the duplicate family records one event, recovery
        // two, exhaustion three. A fresh duplicate adds one; the other tenant has one only.
        IReadOnlyList<OutboxEvent> eventsA;
        OutboxEvent eventB;
        await using (var tx = await setup.BeginTransactionAsync(ct))
        {
            eventsA = await new TransactionalOutbox(a).ReadBatchAsync(tx, 100, ct);
            Assert.Equal(7, eventsA.Count);
            eventB = Assert.Single(await new TransactionalOutbox(b).ReadBatchAsync(tx, 100, ct));
            await tx.RollbackAsync(ct);
        }

        var recovery = eventsA.Where(ev => ev.ResourceId == outage.Steps[0].Outcome.OrderId).ToArray();
        var exhaustion = eventsA.Where(ev => ev.ResourceId == outage.Steps[3].Outcome.OrderId).ToArray();
        Assert.Equal(2, recovery.Length);
        Assert.Equal(3, exhaustion.Length);
        Assert.Null(recovery[0].CausationId);
        Assert.Equal(recovery[0].EventId, recovery[1].CausationId);
        Assert.Null(exhaustion[0].CausationId);
        Assert.Equal(exhaustion[0].EventId, exhaustion[1].CausationId);
        Assert.Equal(exhaustion[1].EventId, exhaustion[2].CausationId);

        var outageEvents = recovery.Concat(exhaustion).ToArray();
        var outageTrace = ProducerContext(recovery[0]).TraceId;
        var outageCorrelation = recovery[0].CorrelationId;
        Assert.All(outageEvents, ev =>
        {
            Assert.Equal(OutboxEventKind.StateChanged, ev.Kind);
            Assert.Equal(outageTrace, ProducerContext(ev).TraceId);
            Assert.Equal(outageCorrelation, ev.CorrelationId);
        });
        Assert.Equal(outageEvents.Length, outageEvents.Select(ev => ProducerContext(ev).SpanId).Distinct().Count());

        var duplicateEvent = Assert.Single(eventsA, ev => ev.ResourceId == duplicate.Steps[0].Outcome.OrderId);
        var freshEvent = Assert.Single(eventsA, ev => ev.ResourceId == fresh.Steps[0].Outcome.OrderId);
        OutboxEvent[] runEvents = [recovery[0], duplicateEvent, freshEvent, eventB];
        Assert.Equal(runEvents.Length, runEvents.Select(ev => ProducerContext(ev).TraceId).Distinct().Count());
        Assert.Equal(runEvents.Length, runEvents.Select(ev => ev.CorrelationId).Distinct().Count());

        const string consumer = "scenarios";
        var pumpA = new OutboxDeliveryPump(a, source, endpoint);
        var pumpB = new OutboxDeliveryPump(b, source, endpoint);
        foreach (var ev in eventsA)
        {
            Assert.Equal(DispatchResult.Published, await pumpA.DispatchOneAsync(ct));
            await VerifyDelivery(pumpA, a, ev);
        }
        Assert.Equal(DispatchResult.Empty, await pumpA.DispatchOneAsync(ct));

        // Replay a delivered controller event into both workspace queues.
        var transportA = new RabbitMqOutboxTransport(a, endpoint);
        var transportB = new RabbitMqOutboxTransport(b, endpoint);
        await transportA.PublishAsync(recovery[1], ct);
        Assert.Equal(BrokerDeliveryResult.Delivered, await pumpA.ConsumeOneAsync(consumer,
            (_, _, _, _) => throw new InvalidOperationException("A duplicate must skip the effect."), ct));
        await transportB.PublishAsync(recovery[1], ct);
        Assert.Equal(BrokerDeliveryResult.Rejected, await pumpB.ConsumeOneAsync(consumer,
            (_, _, _, _) => throw new InvalidOperationException("An event from another workspace must be rejected."), ct));

        Assert.Equal(DispatchResult.Published, await pumpB.DispatchOneAsync(ct));
        await VerifyDelivery(pumpB, b, eventB);
        Assert.Equal(DispatchResult.Empty, await pumpB.DispatchOneAsync(ct));
        Assert.Equal(eventsA.Count, await ReceiptCount(a));
        Assert.Equal(1, await ReceiptCount(b));

        async Task VerifyDelivery(OutboxDeliveryPump pump, Guid expectedWorkspace, OutboxEvent expected)
        {
            var effectRan = false;
            Assert.Equal(BrokerDeliveryResult.Delivered, await pump.ConsumeOneAsync(consumer,
                (_, workspace, ev, _) =>
                {
                    Assert.Equal(expectedWorkspace, workspace);
                    Assert.Equal(expected, ev);
                    var parent = ProducerContext(expected);
                    Assert.True(ev.TryContinueTrace(out var child));
                    Assert.NotNull(child);
                    Assert.Equal(parent.TraceId, child.TraceId);
                    Assert.Equal(parent.SpanId, child.ParentSpanId.GetValueOrDefault());
                    Assert.NotEqual(parent.SpanId, child.SpanId);
                    Assert.Equal(parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded), child.Recorded);
                    Assert.Equal(expected.CorrelationId, child.CorrelationId);
                    Assert.Equal(expected.EventId, child.CausationId);
                    effectRan = true;
                    return Task.CompletedTask;
                }, ct));
            Assert.True(effectRan);
        }

        async Task<int> ReceiptCount(Guid workspace)
        {
            await using var query = new NpgsqlCommand("""
                SELECT count(*)::int FROM chronicle_gate.outbox_receipts
                WHERE workspace_id=@workspace AND consumer_key=@consumer
                """, setup);
            query.Parameters.AddWithValue("workspace", workspace);
            query.Parameters.AddWithValue("consumer", consumer);
            return (int)(await query.ExecuteScalarAsync(ct))!;
        }
    }

    private static ActivityContext ProducerContext(OutboxEvent ev)
    {
        Assert.True(ActivityContext.TryParse(ev.TraceParent, null, true, out var context));
        return context;
    }
}
