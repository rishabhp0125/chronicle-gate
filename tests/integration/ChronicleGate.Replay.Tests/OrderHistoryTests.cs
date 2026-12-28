using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Replay.Tests;

public sealed class OrderHistoryTests
{
    private static readonly DateTimeOffset Time = new(2000,1,1,0,0,0,TimeSpan.Zero);

    [Fact]
    public void ReducerChecksBoundsTerminalTransitionsAndDeterministicSnapshots()
    {
        var identity = new ReplayOrderIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2);
        RecordedAttempt Event(int n, FakePaymentMode mode, SyntheticOrderState state) => new(n, n > 1, mode, state,
            new(Guid.NewGuid(), OutboxEventKind.StateChanged, identity.OrderId, Guid.NewGuid(), null, Time));
        var one = Event(1, FakePaymentMode.Outage, SyntheticOrderState.Pending);
        var two = Event(2, FakePaymentMode.Available, SyntheticOrderState.Paid);
        var history = SyntheticOrderReducer.Reconstruct(identity, [one, two]);
        Assert.Equal(history.Snapshots.ToArray(), SyntheticOrderReducer.Reconstruct(identity, [one,two]).Snapshots.ToArray());
        Assert.Equal(new OrderReplaySnapshot(1, SyntheticOrderState.Pending, 0, one.Evidence), history.AtAttempt(1));
        Assert.Equal(new OrderReplaySnapshot(2, SyntheticOrderState.Paid, 2, two.Evidence), history.Latest);
        Assert.Throws<ArgumentOutOfRangeException>(() => history.AtAttempt(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => history.AtAttempt(3));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, []));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, [two,one]));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, [one,two with { Evidence = one.Evidence }]));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, [one with { Outcome = SyntheticOrderState.Paid }]));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, [one with { IsRetry = true }]));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, [one with { Evidence=one.Evidence with { ResourceId=Guid.NewGuid() } }]));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, [one,two,Event(3,FakePaymentMode.Outage,SyntheticOrderState.Exhausted)]));
        Assert.Throws<InvalidOperationException>(() => SyntheticOrderReducer.Reconstruct(identity, [one,one,one,one]));
        var terminal = SyntheticOrderReducer.Reconstruct(identity, [one,
            Event(2,FakePaymentMode.Outage,SyntheticOrderState.Pending),
            Event(3,FakePaymentMode.Outage,SyntheticOrderState.Exhausted)]);
        Assert.Equal(SyntheticOrderState.Exhausted, terminal.Latest.State);
        Assert.Equal(0, terminal.Latest.ConsumedUnits);
    }

    [Fact]
    public async Task ActualCommittedReceiptsReconstructIsolatedHistoryWithoutEffects()
    {
        await using var postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await postgres.StartAsync(ct);
        var cs = postgres.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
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
        var order = Guid.NewGuid();
        var correlation = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'Replay A'),(@b,'Replay B');", setup))
        {
            seed.Parameters.AddWithValue("a", a); seed.Parameters.AddWithValue("b", b);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var commerceA = new SyntheticCommerce(a, source);
        var commerceB = new SyntheticCommerce(b, source);
        Assert.True(await commerceA.SeedInventoryAsync(product, 5, ct));
        Assert.True(await commerceB.SeedInventoryAsync(product, 0, ct));
        var first = new SyntheticOrderCommand(order,product,2,Guid.NewGuid(),correlation,null,Time,FakePaymentMode.Outage);
        // Intentionally identical timestamp: event sequence is the persisted attempt ordinal.
        var next = first with { OperationId=Guid.NewGuid(), CausationId=first.OperationId, Payment=FakePaymentMode.Available };
        Assert.Equal(SyntheticOrderState.Pending,(await commerceA.PlaceAsync(first,ct)).State);
        Assert.Equal(SyntheticOrderState.Paid,(await commerceA.RetryAsync(next,ct)).State);
        Assert.True((await commerceA.RetryAsync(next,ct)).Replayed);
        var readA = new OrderHistoryRepository(a, source);
        var readB = new OrderHistoryRepository(b, source);
        Assert.Null(await readB.ReadAsync(order,ct));
        Assert.Equal(SyntheticOrderState.SoldOut,(await commerceB.PlaceAsync(first with { Payment=FakePaymentMode.Available },ct)).State);

        var history = Assert.IsType<OrderReplayHistory>(await readA.ReadAsync(order,ct));
        var repeated = Assert.IsType<OrderReplayHistory>(await readA.ReadAsync(order,ct));
        Assert.Equal(history.Snapshots.ToArray(), repeated.Snapshots.ToArray());
        Assert.Equal(a, history.Order.WorkspaceId);
        Assert.Equal(SyntheticOrderState.Pending, history.AtAttempt(1).State);
        Assert.Equal(0, history.AtAttempt(1).ConsumedUnits);
        Assert.Equal(first.OperationId, history.AtAttempt(1).Evidence.EventId);
        Assert.Equal(SyntheticOrderState.Paid, history.Latest.State);
        Assert.Equal(2, history.Latest.Attempt);
        Assert.Equal(2, history.Latest.ConsumedUnits);
        Assert.Equal(first.OperationId, history.Latest.Evidence.CausationId);
        Assert.Equal(next.OperationId, history.Latest.Evidence.EventId);
        var foreign = Assert.IsType<OrderReplayHistory>(await readB.ReadAsync(order,ct));
        Assert.Equal(b,foreign.Order.WorkspaceId);
        Assert.Equal(SyntheticOrderState.SoldOut,foreign.Latest.State);
        Assert.Equal(0,foreign.Latest.ConsumedUnits);
        Assert.Equal(3,await commerceA.ReadStockAsync(product,ct));
        Assert.Equal(0,await commerceB.ReadStockAsync(product,ct));
        Assert.Null(await readA.ReadAsync(Guid.NewGuid(),ct));

        // Corrupt only the disposable current row; reject a history that disagrees.
        await using (var tamper = new NpgsqlCommand("UPDATE chronicle_gate.demo_orders SET state='SoldOut' WHERE workspace_id=@w AND order_id=@o",setup))
        {
            tamper.Parameters.AddWithValue("w",a); tamper.Parameters.AddWithValue("o",order);
            Assert.Equal(1,await tamper.ExecuteNonQueryAsync(ct));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(()=>readA.ReadAsync(order,ct));
        // Restore the disposable fixture, then remove one metadata event. B's identical
        // operation ID must not substitute for missing evidence in A.
        await using (var remove = new NpgsqlCommand("""
            UPDATE chronicle_gate.demo_orders SET state='Paid' WHERE workspace_id=@w AND order_id=@o;
            DELETE FROM chronicle_gate.outbox WHERE workspace_id=@w AND event_id=@e;
            """,setup))
        {
            remove.Parameters.AddWithValue("w",a); remove.Parameters.AddWithValue("o",order); remove.Parameters.AddWithValue("e",first.OperationId);
            await remove.ExecuteNonQueryAsync(ct);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(()=>readA.ReadAsync(order,ct));
        Assert.Equal(SyntheticOrderState.SoldOut,Assert.IsType<OrderReplayHistory>(await readB.ReadAsync(order,ct)).Latest.State);
        Assert.Equal(3,await commerceA.ReadStockAsync(product,ct));
    }
}
