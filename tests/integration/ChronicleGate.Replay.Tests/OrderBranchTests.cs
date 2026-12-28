using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Replay.Tests;

public sealed class OrderBranchTests
{
    private static readonly DateTimeOffset Time = new(2000,1,1,0,0,0,TimeSpan.Zero);

    [Fact]
    public void RegisteredForkUsesOnlyExplicitStockAndComparesSameOrdinal()
    {
        var identity = new ReplayOrderIdentity(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),3);
        var correlation = Guid.NewGuid();
        var first = new RecordedAttempt(1,false,FakePaymentMode.Outage,SyntheticOrderState.Pending,
            new(Guid.NewGuid(),OutboxEventKind.StateChanged,identity.OrderId,correlation,null,Time));
        var second = new RecordedAttempt(2,true,FakePaymentMode.Available,SyntheticOrderState.Paid,
            new(Guid.NewGuid(),OutboxEventKind.StateChanged,identity.OrderId,correlation,first.Evidence.EventId,Time));
        var observed = SyntheticOrderReducer.Reconstruct(identity,[first,second]);
        var branchId = Guid.NewGuid();
        var alternative = CounterfactualOrderSimulator.ForkObserved(observed,branchId,1,FakePaymentMode.Outage,5);
        Assert.Equal(alternative,CounterfactualOrderSimulator.ForkObserved(observed,branchId,1,FakePaymentMode.Outage,5));
        Assert.Equal(first.Evidence.EventId,alternative.ObservedAnchorEventId);
        Assert.Equal(SyntheticOrderState.Pending,alternative.SimulatedState);
        Assert.Equal(SyntheticOrderState.Paid,alternative.ObservedStateAtSameAttempt!.Value);
        Assert.Equal(-3,alternative.ConsumptionDifference!.Value);
        Assert.True(alternative.OutcomeChanged!.Value);
        Assert.Equal(5,alternative.SimulatedStockAfter);
        var available = CounterfactualOrderSimulator.ForkObserved(observed,Guid.NewGuid(),1,FakePaymentMode.Available,5);
        Assert.Equal(SyntheticOrderState.Paid,available.SimulatedState);
        Assert.Equal(2,available.SimulatedStockAfter);
        Assert.False(available.OutcomeChanged!.Value);
        Assert.Equal(0,available.ConsumptionDifference!.Value);
        var soldOut = CounterfactualOrderSimulator.ForkObserved(observed,Guid.NewGuid(),1,FakePaymentMode.Available,2);
        Assert.Equal(SyntheticOrderState.SoldOut,soldOut.SimulatedState);
        Assert.Equal(2,soldOut.SimulatedStockAfter);
        Assert.Throws<ArgumentException>(()=>CounterfactualOrderSimulator.ForkObserved(observed,Guid.Empty,1,FakePaymentMode.Available,3));
        Assert.Throws<ArgumentException>(()=>CounterfactualOrderSimulator.ForkObserved(observed,Guid.NewGuid(),1,FakePaymentMode.Available,-1));
        Assert.Throws<ArgumentException>(()=>CounterfactualOrderSimulator.ForkObserved(observed,Guid.NewGuid(),1,FakePaymentMode.Available,1001));
        Assert.Throws<ArgumentException>(()=>CounterfactualOrderSimulator.ForkObserved(observed,Guid.NewGuid(),1,(FakePaymentMode)99,3));
        Assert.Throws<InvalidOperationException>(()=>CounterfactualOrderSimulator.ForkObserved(observed,Guid.NewGuid(),2,FakePaymentMode.Available,3));
        Assert.Equal(SyntheticOrderState.Paid,observed.Latest.State);
        Assert.Equal(3,observed.Latest.ConsumedUnits);
    }

    [Fact]
    public async Task PostgreSqlPersistsBoundedIsolatedHierarchyWithoutExecutingSideEffects()
    {
        await using var postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await postgres.StartAsync(ct);
        var cs=postgres.GetConnectionString();
        await using var tenant=new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var outbox=new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await outbox.Database.MigrateAsync(ct);
        await using var commerceMigration=new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(cs));
        await commerceMigration.Database.MigrateAsync(ct);
        await using var migration=new ReplayBranchMigrationContext(ReplayBranchMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync(ct);
        await using var source=NpgsqlDataSource.Create(cs);
        await using var setup=await source.OpenConnectionAsync(ct);
        var a=Guid.NewGuid(); var b=Guid.NewGuid(); var order=Guid.NewGuid(); var product=Guid.NewGuid();
        await using(var seed=new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'Replay A'),(@b,'Replay B')",setup))
        {
            seed.Parameters.AddWithValue("a",a); seed.Parameters.AddWithValue("b",b);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var commerce=new SyntheticCommerce(a,source);
        await commerce.SeedInventoryAsync(product,5,ct);
        var first=new SyntheticOrderCommand(order,product,2,Guid.NewGuid(),Guid.NewGuid(),null,Time,FakePaymentMode.Outage);
        Assert.Equal(SyntheticOrderState.Pending,(await commerce.PlaceAsync(first,ct)).State);
        var retry=first with { OperationId=Guid.NewGuid(),CausationId=first.OperationId,Payment=FakePaymentMode.Available };
        Assert.Equal(SyntheticOrderState.Paid,(await commerce.RetryAsync(retry,ct)).State);
        var actual=new OrderHistoryRepository(a,source);
        var history=Assert.IsType<OrderReplayHistory>(await actual.ReadAsync(order,ct));
        var branches=new OrderBranchRepository(a,source);
        var foreign=new OrderBranchRepository(b,source);
        var rootId=Guid.NewGuid(); var childId=Guid.NewGuid();
        var root=Assert.IsType<CounterfactualOrderBranch>(await branches.ForkObservedAsync(rootId,order,1,FakePaymentMode.Outage,4,ct));
        Assert.Equal(root,await branches.ReadAsync(rootId,ct));
        Assert.Equal(root,await branches.ForkObservedAsync(rootId,order,1,FakePaymentMode.Outage,4,ct));
        Assert.Null(root.ParentBranchId);
        Assert.Equal(2,root.Attempt);
        Assert.Equal(SyntheticOrderState.Pending,root.SimulatedState);
        Assert.Equal(-2,root.ConsumptionDifference!.Value);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>branches.ForkObservedAsync(rootId,order,1,FakePaymentMode.Available,4,ct));
        var child=Assert.IsType<CounterfactualOrderBranch>(await branches.ForkChildAsync(childId,rootId,FakePaymentMode.Available,ct));
        Assert.Equal(rootId,child.ParentBranchId!.Value);
        Assert.Equal(first.OperationId,child.ObservedAnchorEventId);
        Assert.Equal(3,child.Attempt);
        Assert.Equal(SyntheticOrderState.Paid,child.SimulatedState);
        Assert.Equal(4,child.AssumedStockBefore);
        Assert.Equal(2,child.SimulatedStockAfter);
        Assert.Null(child.ObservedStateAtSameAttempt);
        Assert.Null(child.OutcomeChanged);
        Assert.Null(child.ConsumptionDifference);
        Assert.Equal(child,await branches.ReadAsync(childId,ct));
        var exhausted=Assert.IsType<CounterfactualOrderBranch>(await branches.ForkChildAsync(Guid.NewGuid(),rootId,FakePaymentMode.Outage,ct));
        Assert.Equal(SyntheticOrderState.Exhausted,exhausted.SimulatedState);
        Assert.Equal(0,exhausted.SimulatedConsumedUnits);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>branches.ForkChildAsync(Guid.NewGuid(),childId,FakePaymentMode.Outage,ct));
        Assert.Null(await foreign.ReadAsync(rootId,ct));
        Assert.Null(await foreign.ForkChildAsync(Guid.NewGuid(),rootId,FakePaymentMode.Available,ct));
        Assert.Null(await foreign.ForkObservedAsync(Guid.NewGuid(),order,1,FakePaymentMode.Available,4,ct));

        // Actual persisted order history and inventory remain unchanged.
        Assert.Equal(history.Snapshots.ToArray(),Assert.IsType<OrderReplayHistory>(await actual.ReadAsync(order,ct)).Snapshots.ToArray());
        Assert.Equal(3,await commerce.ReadStockAsync(product,ct));
        await using(var effects=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.demo_payment_attempts WHERE workspace_id=@a),
                   (SELECT count(*) FROM chronicle_gate.outbox WHERE workspace_id=@a)
            """,setup))
        {
            effects.Parameters.AddWithValue("a",a);
            await using var row=await effects.ExecuteReaderAsync(ct);
            Assert.True(await row.ReadAsync(ct));
            Assert.Equal(2L,row.GetInt64(0)); Assert.Equal(2L,row.GetInt64(1));
        }

        // Reach the actual bounded per-tenant cap (three branches already exist).
        for(var i=3;i<OrderBranchRepository.MaxBranchesPerWorkspace-1;i++)
            Assert.NotNull(await branches.ForkObservedAsync(Guid.NewGuid(),order,1,FakePaymentMode.Outage,4,ct));
        async Task<bool> TryFinalSlot()
        {
            try { return await branches.ForkObservedAsync(Guid.NewGuid(),order,1,FakePaymentMode.Outage,4,ct) is not null; }
            catch(InvalidOperationException e) when(e.Message=="Workspace replay branch cap reached.") { return false; }
        }
        Assert.Single((await Task.WhenAll(TryFinalSlot(),TryFinalSlot())).Where(ok=>ok));
        Assert.Equal(root,await branches.ForkObservedAsync(rootId,order,1,FakePaymentMode.Outage,4,ct));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>branches.ForkObservedAsync(Guid.NewGuid(),order,1,FakePaymentMode.Outage,4,ct));

        await using var update=new NpgsqlCommand("UPDATE chronicle_gate.replay_order_branches SET assumed_stock=assumed_stock WHERE workspace_id=@a AND branch_id=@id",setup);
        update.Parameters.AddWithValue("a",a); update.Parameters.AddWithValue("id",rootId);
        await Assert.ThrowsAsync<PostgresException>(()=>update.ExecuteNonQueryAsync(ct));
    }
}
