using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Replay.Tests;

public sealed class OrderSandboxReplayTests
{
    private static readonly DateTimeOffset Time = new(2000,1,1,0,0,0,TimeSpan.Zero);

    [Fact]
    public void FullAndSelectiveReuseRecordedModesAndOnlyHypotheticalInventory()
    {
        var order = new ReplayOrderIdentity(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),2);
        var correlation = Guid.NewGuid();
        RecordedAttempt Step(int n, FakePaymentMode mode, SyntheticOrderState outcome) =>
            new(n,n>1,mode,outcome,new(Guid.NewGuid(),OutboxEventKind.StateChanged,
                order.OrderId,correlation,null,Time));
        var first = Step(1,FakePaymentMode.Outage,SyntheticOrderState.Pending);
        var second = Step(2,FakePaymentMode.Outage,SyntheticOrderState.Pending);
        var third = Step(3,FakePaymentMode.Available,SyntheticOrderState.Paid);
        RecordedAttempt[] mutableReceipts = [first,second,third];
        var observed = SyntheticOrderReducer.Reconstruct(order,mutableReceipts);
        mutableReceipts[0] = third; // The validated history remains immutable.
        Assert.Equal(first,observed.Attempts[0]);

        var full = SyntheticOrderSandboxReplay.Full(observed,5);
        Assert.Equal(SandboxReplayMode.Full,full.Mode);
        Assert.Null(full.AnchorAttempt);
        Assert.Null(full.ObservedAnchorEventId);
        Assert.Equal(CounterfactualOrderSimulator.Version,full.ReducerVersion);
        Assert.Equal(new[] {1,2,3},full.Steps.Select(s=>s.Attempt).ToArray());
        Assert.Equal(new[] {first.Evidence.EventId,second.Evidence.EventId,third.Evidence.EventId},
            full.Steps.Select(s=>s.ObservedEventId).ToArray());
        Assert.Equal(new[] {FakePaymentMode.Outage,FakePaymentMode.Outage,FakePaymentMode.Available},
            full.Steps.Select(s=>s.ReplayedPaymentMode).ToArray());
        Assert.All(full.Steps,s=>Assert.Equal(Time,s.RecordedOccurredAt));
        Assert.All(full.Steps,s=>Assert.False(s.OutcomeChanged));
        Assert.Equal(3,full.Latest.SimulatedStockAfter);
        Assert.Equal(2,full.Latest.SimulatedConsumedUnits);
        Assert.Equal(0,full.Latest.ConsumptionDifference);
        Assert.Equal(full.Steps.ToArray(),SyntheticOrderSandboxReplay.Full(observed,5).Steps.ToArray());

        var prefixWindow = SyntheticOrderSandboxReplay.Selective(observed,1,2,5);
        Assert.Equal(SandboxReplayMode.Selective,prefixWindow.Mode);
        Assert.Equal(1,prefixWindow.AnchorAttempt);
        Assert.Equal(first.Evidence.EventId,prefixWindow.ObservedAnchorEventId);
        Assert.Single(prefixWindow.Steps);
        Assert.Equal(full.Steps[1],prefixWindow.Latest);
        var suffix = SyntheticOrderSandboxReplay.Selective(observed,2,3,5);
        Assert.Equal(full.Latest,suffix.Latest);

        var changed = SyntheticOrderSandboxReplay.Selective(observed,2,3,1);
        Assert.Equal(SyntheticOrderState.SoldOut,changed.Latest.SimulatedState);
        Assert.Equal(SyntheticOrderState.Paid,changed.Latest.ObservedState);
        Assert.True(changed.Latest.OutcomeChanged);
        Assert.Equal(-2,changed.Latest.ConsumptionDifference);
        Assert.Equal(1,changed.Latest.SimulatedStockAfter);
        var alternativeFull = SyntheticOrderSandboxReplay.Full(observed,1);
        Assert.Equal(changed.Latest,alternativeFull.Latest);
        var fork = CounterfactualOrderSimulator.ForkObserved(observed,Guid.NewGuid(),2,FakePaymentMode.Available,1);
        Assert.Equal(fork.SimulatedState,changed.Latest.SimulatedState);
        Assert.Equal(fork.SimulatedStockAfter,changed.Latest.SimulatedStockAfter);

        Assert.Throws<ArgumentOutOfRangeException>(()=>SyntheticOrderSandboxReplay.Full(observed,-1));
        Assert.Throws<ArgumentOutOfRangeException>(()=>SyntheticOrderSandboxReplay.Full(observed,SyntheticCommerce.MaxInitialStock+1));
        Assert.Throws<ArgumentOutOfRangeException>(()=>SyntheticOrderSandboxReplay.Selective(observed,0,2,5));
        Assert.Throws<ArgumentOutOfRangeException>(()=>SyntheticOrderSandboxReplay.Selective(observed,2,2,5));
        Assert.Throws<ArgumentOutOfRangeException>(()=>SyntheticOrderSandboxReplay.Selective(observed,3,4,5));
        Assert.Throws<ArgumentOutOfRangeException>(()=>SyntheticOrderSandboxReplay.Selective(observed,1,4,5));
        Assert.Equal(SyntheticOrderState.Paid,observed.Latest.State);
        Assert.Equal(2,observed.Latest.ConsumedUnits);
        var exhausted = SyntheticOrderReducer.Reconstruct(order,[first,second,
            Step(3,FakePaymentMode.Outage,SyntheticOrderState.Exhausted)]);
        Assert.Equal(SyntheticOrderState.Exhausted,SyntheticOrderSandboxReplay.Full(exhausted,5).Latest.SimulatedState);
        Assert.Equal(5,SyntheticOrderSandboxReplay.Full(exhausted,5).Latest.SimulatedStockAfter);
        var single = SyntheticOrderReducer.Reconstruct(order,[Step(1,FakePaymentMode.Available,SyntheticOrderState.Paid)]);
        Assert.Single(SyntheticOrderSandboxReplay.Full(single,3).Steps);
    }

    [Fact]
    public async Task ScopedReplayReadsActualEvidenceWithoutChangingAnyCommerceState()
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
        await using var commerceMigration = new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(cs));
        await commerceMigration.Database.MigrateAsync(ct);
        await using var source = NpgsqlDataSource.Create(cs);
        await using var setup = await source.OpenConnectionAsync(ct);
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var product = Guid.NewGuid(); var order = Guid.NewGuid();
        await using(var seed = new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B')",setup))
        {
            seed.Parameters.AddWithValue("a",a); seed.Parameters.AddWithValue("b",b);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var commerceA = new SyntheticCommerce(a,source);
        var commerceB = new SyntheticCommerce(b,source);
        await commerceA.SeedInventoryAsync(product,5,ct);
        await commerceB.SeedInventoryAsync(product,0,ct);
        var first = new SyntheticOrderCommand(order,product,2,Guid.NewGuid(),Guid.NewGuid(),null,Time,FakePaymentMode.Outage);
        await commerceA.PlaceAsync(first,ct);
        var retry = first with { OperationId=Guid.NewGuid(),CausationId=first.OperationId,Payment=FakePaymentMode.Available };
        await commerceA.RetryAsync(retry,ct);
        var aReplay = new RegisteredOrderReplay(a,source);
        var bReplay = new RegisteredOrderReplay(b,source);
        Assert.Null(await bReplay.FullAsync(order,5,ct));
        Assert.Null(await bReplay.SelectiveAsync(order,1,2,5,ct));
        await commerceB.PlaceAsync(first with { Payment=FakePaymentMode.Available },ct);

        var observedA = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(a,source).ReadAsync(order,ct));
        var full = Assert.IsType<SandboxOrderReplay>(await aReplay.FullAsync(order,1,ct));
        var window = Assert.IsType<SandboxOrderReplay>(await aReplay.SelectiveAsync(order,1,2,1,ct));
        Assert.Equal(a,full.Order.WorkspaceId);
        Assert.Equal(retry.OperationId,window.Latest.ObservedEventId);
        Assert.Equal(full.Latest,window.Latest);
        Assert.Equal(SyntheticOrderState.SoldOut,window.Latest.SimulatedState);
        Assert.Equal(SyntheticOrderState.Paid,window.Latest.ObservedState);

        var foreignSimulation = Assert.IsType<SandboxOrderReplay>(await bReplay.FullAsync(order,2,ct));
        Assert.Equal(b,foreignSimulation.Order.WorkspaceId);
        Assert.Single(foreignSimulation.Steps);
        Assert.Equal(SyntheticOrderState.SoldOut,foreignSimulation.Latest.ObservedState);
        Assert.Equal(SyntheticOrderState.Paid,foreignSimulation.Latest.SimulatedState);
        Assert.Null(await aReplay.FullAsync(Guid.NewGuid(),1,ct));
        Assert.Equal(3,await commerceA.ReadStockAsync(product,ct));
        Assert.Equal(0,await commerceB.ReadStockAsync(product,ct));
        Assert.Equal(observedA.Snapshots.ToArray(),
            Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(a,source).ReadAsync(order,ct)).Snapshots.ToArray());
        await using(var effects = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.demo_payment_attempts WHERE workspace_id=@a),
                   (SELECT count(*) FROM chronicle_gate.outbox WHERE workspace_id=@a),
                   (SELECT count(*) FROM chronicle_gate.demo_payment_attempts WHERE workspace_id=@b),
                   (SELECT count(*) FROM chronicle_gate.outbox WHERE workspace_id=@b)
            """,setup))
        {
            effects.Parameters.AddWithValue("a",a); effects.Parameters.AddWithValue("b",b);
            await using var reader = await effects.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(2L,reader.GetInt64(0)); Assert.Equal(2L,reader.GetInt64(1));
            Assert.Equal(1L,reader.GetInt64(2)); Assert.Equal(1L,reader.GetInt64(3));
        }
    }
}
