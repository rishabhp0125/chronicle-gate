using ChronicleGate.DeveloperSdk;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Demo.Tests;

public sealed class SyntheticCommerceTests
{
    [Fact]
    public async Task RealPostgresOrderRetriesDeduplicateAndRollbackStockAndOutbox()
    {
        await using var postgres = new PostgreSqlBuilder().WithImage(CommerceTestImages.Postgres).Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await postgres.StartAsync(ct);
        var cs = postgres.GetConnectionString();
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
        var product = Guid.NewGuid();
        var foreignProduct = Guid.NewGuid();
        var order = Guid.NewGuid();
        var time = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
        await using (var seed = new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'Synthetic A'),(@b,'Synthetic B');", setup))
        {
            seed.Parameters.AddWithValue("a", a);
            seed.Parameters.AddWithValue("b", b);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var first = new SyntheticCommerce(a, source);
        var second = new SyntheticCommerce(b, source);
        Assert.True(await first.SeedInventoryAsync(product, 5, ct));
        Assert.True(await second.SeedInventoryAsync(product, 9, ct));
        Assert.True(await second.SeedInventoryAsync(foreignProduct, 2, ct));
        Assert.False(await first.SeedInventoryAsync(product, 999, ct));
        Assert.Equal(5, await first.ReadStockAsync(product, ct));
        Assert.Null(await first.ReadStockAsync(foreignProduct, ct));

        SyntheticOrderCommand Make(Guid orderId, Guid productId, int quantity, FakePaymentMode mode) =>
            new(orderId, productId, quantity, Guid.NewGuid(), Guid.NewGuid(), null, time, mode);

        var outage = Make(order, product, 2, FakePaymentMode.Outage);
        var trace = TraceEnvelope.Start(outage.CorrelationId, recorded: true);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            first.PlaceAsync(outage with { Trace = TraceEnvelope.Start() }, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            first.PlaceAsync(outage with { Trace = trace.Child(Guid.NewGuid()) }, ct));
        Assert.Equal(5, await first.ReadStockAsync(product, ct));
        outage = outage with { Trace = trace };
        var initial = await first.PlaceAsync(outage, ct);
        Assert.Equal(new SyntheticOrderResult(order, SyntheticOrderState.Pending, 1, false), initial);
        Assert.Equal(initial with { Replayed = true }, await first.PlaceAsync(outage, ct));
        Assert.Equal(initial with { Replayed = true }, await first.PlaceAsync(outage with
        { Trace = TraceEnvelope.Start(outage.CorrelationId) }, ct));
        Assert.Equal(initial with { Replayed = true }, await first.PlaceAsync(outage with { OperationId = Guid.NewGuid() }, ct));
        Assert.Equal(5, await first.ReadStockAsync(product, ct));

        var recovered = outage with { Payment = FakePaymentMode.Available, OperationId = Guid.NewGuid(), CausationId = outage.OperationId,
            Trace = trace.Child(outage.OperationId) };
        var paid = await first.RetryAsync(recovered, ct);
        Assert.Equal(new SyntheticOrderResult(order, SyntheticOrderState.Paid, 2, false), paid);
        Assert.Equal(paid with { Replayed = true }, await first.RetryAsync(recovered, ct));
        Assert.Equal(initial with { Replayed = true }, await first.PlaceAsync(outage, ct));
        Assert.Equal(paid with { Replayed = true }, await first.PlaceAsync(outage with { OperationId = Guid.NewGuid() }, ct));
        Assert.Equal(3, await first.ReadStockAsync(product, ct));
        Assert.Equal(9, await second.ReadStockAsync(product, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.PlaceAsync(outage with { Quantity = 3 }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.PlaceAsync(outage with { Payment = FakePaymentMode.Available }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.PlaceAsync(Make(Guid.NewGuid(), foreignProduct, 1, FakePaymentMode.Available), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.RetryAsync(Make(Guid.NewGuid(), product, 1, FakePaymentMode.Available), ct));

        // Identical opaque IDs in another trusted workspace are independent.
        Assert.Equal(SyntheticOrderState.Pending, (await second.PlaceAsync(outage, ct)).State);
        Assert.Equal(SyntheticOrderState.Paid, (await second.RetryAsync(recovered, ct)).State);
        Assert.Equal(7, await second.ReadStockAsync(product, ct));

        // Permanent outage stops after three attempts without consuming inventory.
        var failed = Make(Guid.NewGuid(), product, 1, FakePaymentMode.Outage);
        Assert.Equal(SyntheticOrderState.Pending, (await first.PlaceAsync(failed, ct)).State);
        Assert.Equal(SyntheticOrderState.Pending, (await first.RetryAsync(failed with { OperationId = Guid.NewGuid() }, ct)).State);
        var terminal = await first.RetryAsync(failed with { OperationId = Guid.NewGuid() }, ct);
        Assert.Equal(new SyntheticOrderResult(failed.OrderId, SyntheticOrderState.Exhausted, 3, false), terminal);
        Assert.Equal(terminal with { Replayed = true }, await first.RetryAsync(failed with
        { OperationId = Guid.NewGuid(), Payment = FakePaymentMode.Available }, ct));
        Assert.Equal(3, await first.ReadStockAsync(product, ct));

        // Force an actual conflicting outbox event after stock mutation would occur.
        var collision = Make(Guid.NewGuid(), product, 1, FakePaymentMode.Available);
        collision = collision with { Trace = TraceEnvelope.Start(collision.CorrelationId) };
        await using (var tx = await setup.BeginTransactionAsync(ct))
        {
            Assert.True(await new TransactionalOutbox(a).AppendAsync(tx, new OutboxEvent(collision.OperationId,
                OutboxEventKind.StateChanged, Guid.NewGuid(), collision.CorrelationId, null, time), ct));
            await tx.CommitAsync(ct);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.PlaceAsync(collision, ct));
        Assert.Equal(3, await first.ReadStockAsync(product, ct));
        // A fresh operation for the same order can now succeed; its prior insert was rolled back.
        Assert.Equal(SyntheticOrderState.Paid, (await first.PlaceAsync(collision with { OperationId = Guid.NewGuid() }, ct)).State);
        Assert.Equal(2, await first.ReadStockAsync(product, ct));

        // Concurrent stock requests may not oversell (exactly one can acquire the last two units).
        var race = await Task.WhenAll(
            first.PlaceAsync(Make(Guid.NewGuid(), product, 2, FakePaymentMode.Available), ct),
            first.PlaceAsync(Make(Guid.NewGuid(), product, 2, FakePaymentMode.Available), ct));
        Assert.Single(race.Where(x => x.State == SyntheticOrderState.Paid));
        Assert.Single(race.Where(x => x.State == SyntheticOrderState.SoldOut));
        Assert.Equal(0, await first.ReadStockAsync(product, ct));
        Assert.Equal(7, await second.ReadStockAsync(product, ct));

        await using var readTx = await setup.BeginTransactionAsync(ct);
        var eventsA = await new TransactionalOutbox(a).ReadBatchAsync(readTx, 100, ct);
        var eventsB = await new TransactionalOutbox(b).ReadBatchAsync(readTx, 100, ct);
        Assert.Equal(9, eventsA.Count); // 2 recovery + 3 outage + collision fixture + 1 recovery + 2 concurrent
        Assert.Equal(2, eventsB.Count);
        var recoveredEvent = Assert.Single(eventsA.Where(x => x.EventId == recovered.OperationId));
        Assert.Equal(outage.OperationId, recoveredEvent.CausationId);
        Assert.Equal(recovered.Trace!.Headers()[TraceEnvelope.TraceParentHeader], recoveredEvent.TraceParent);
        Assert.Equal(trace.Headers()[TraceEnvelope.TraceParentHeader],
            Assert.Single(eventsA.Where(x => x.EventId == outage.OperationId)).TraceParent);
        await readTx.RollbackAsync(ct);
    }
}
