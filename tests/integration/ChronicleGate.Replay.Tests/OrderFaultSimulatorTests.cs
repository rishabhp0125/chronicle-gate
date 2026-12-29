using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Replay.Tests;

public sealed class OrderFaultSimulatorTests
{
    private static readonly DateTimeOffset Time = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static OrderReplayHistory History()
    {
        var order = new ReplayOrderIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2);
        var correlation = Guid.NewGuid();
        RecordedAttempt Step(int n, FakePaymentMode mode, SyntheticOrderState outcome) =>
            new(n, n > 1, mode, outcome, new(Guid.NewGuid(), OutboxEventKind.StateChanged,
                order.OrderId, correlation, null, Time));
        return SyntheticOrderReducer.Reconstruct(order, [
            Step(1, FakePaymentMode.Outage, SyntheticOrderState.Pending),
            Step(2, FakePaymentMode.Outage, SyntheticOrderState.Pending),
            Step(3, FakePaymentMode.Available, SyntheticOrderState.Paid)]);
    }

    [Fact]
    public void OutageChangesRecordedSuccessAndPreservesEvidenceWithoutInventingAttempts()
    {
        var observed = History();
        var plan = new OrderFaultInjection[] { new(3, SyntheticOrderFaultKind.PaymentOutage) };
        var result = SyntheticOrderFaultSimulator.Run(observed, 5, plan);
        Assert.Equal(3, result.Steps.Count);
        Assert.Equal(observed.Order, result.Order);
        Assert.Equal(observed.Snapshots.Select(s => s.Evidence.EventId).ToArray(),
            result.Steps.Select(s => s.ObservedEventId).ToArray());
        Assert.Equal(SyntheticOrderState.Exhausted, result.Latest.SimulatedState);
        Assert.Equal(SyntheticOrderState.Paid, result.Latest.ObservedState);
        Assert.Equal(-2, result.Latest.ConsumptionDifference);
        Assert.True(result.Latest.OutcomeChanged);
        Assert.True(result.Latest.FaultApplied);
        Assert.Equal(5, result.Latest.SimulatedStockAfter);
        Assert.False(result.Steps[0].OutcomeChanged);
        Assert.Equal(result.Steps.ToArray(), SyntheticOrderFaultSimulator.Run(observed, 5, plan).Steps.ToArray());
        Assert.Equal(SyntheticOrderState.Paid, observed.Latest.State);
    }

    [Fact]
    public void RecoveryTerminatesEarlyAndExplicitlySkipsLaterPlannedFault()
    {
        var observed = History();
        var result = SyntheticOrderFaultSimulator.Run(observed, 5, [
            new(3, SyntheticOrderFaultKind.PaymentOutage),
            new(1, SyntheticOrderFaultKind.PaymentRecovery)]);
        Assert.True(result.Steps[0].FaultApplied);
        Assert.Equal(SyntheticOrderState.Paid, result.Steps[0].SimulatedState);
        Assert.Equal(2, result.Steps[0].SimulatedConsumedUnits);
        Assert.Equal(3, result.Steps[0].SimulatedStockAfter);
        Assert.True(result.Steps[1].SkippedAfterTerminal);
        Assert.True(result.Steps[2].SkippedAfterTerminal);
        Assert.NotNull(result.Latest.PlannedFault);
        Assert.False(result.Latest.FaultApplied);
        Assert.Null(result.Latest.SimulatedPaymentMode);
        Assert.Equal(3, result.Latest.SimulatedStockAfter);
        Assert.Equal(2, result.Latest.SimulatedConsumedUnits);
        Assert.Equal(0, result.Latest.ConsumptionDifference);
        var soldOut = SyntheticOrderFaultSimulator.Run(observed, 1, [
            new(1, SyntheticOrderFaultKind.PaymentRecovery)]);
        Assert.Equal(SyntheticOrderState.SoldOut, soldOut.Latest.SimulatedState);
        Assert.Equal(0, soldOut.Latest.SimulatedConsumedUnits);
        Assert.Equal(1, soldOut.Latest.SimulatedStockAfter);
    }

    [Fact]
    public void DuplicateRecordedEventIsIgnoredAndDoesNotConsumeTwice()
    {
        var observed = History();
        var result = SyntheticOrderFaultSimulator.Run(observed, 5, [
            new(1, SyntheticOrderFaultKind.DuplicateEvent), new(3, SyntheticOrderFaultKind.DuplicateEvent)]);
        Assert.True(result.Steps[0].DuplicateIgnored);
        Assert.True(result.Latest.DuplicateIgnored);
        Assert.Equal(SyntheticOrderState.Pending, result.Steps[0].SimulatedState);
        Assert.Equal(5, result.Steps[0].SimulatedStockAfter);
        Assert.Equal(3, result.Steps.Count);
        Assert.Equal(2, result.Latest.SimulatedConsumedUnits);
        Assert.Equal(3, result.Latest.SimulatedStockAfter);
        Assert.All(result.Steps, s => Assert.False(s.OutcomeChanged));
    }

    [Fact]
    public void RejectsUnsupportedAndAmbiguousFaultPlansAndUnboundedStock()
    {
        var observed = History();
        var outage = new OrderFaultInjection(1, SyntheticOrderFaultKind.PaymentOutage);
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticOrderFaultSimulator.Run(observed, -1, [outage]));
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticOrderFaultSimulator.Run(observed, SyntheticCommerce.MaxInitialStock + 1, [outage]));
        Assert.Throws<ArgumentException>(() => SyntheticOrderFaultSimulator.Run(observed, 5, []));
        Assert.Throws<ArgumentException>(() => SyntheticOrderFaultSimulator.Run(observed, 5, [outage, outage]));
        Assert.Throws<ArgumentException>(() => SyntheticOrderFaultSimulator.Run(observed, 5, [outage with { Attempt = 4 }]));
        Assert.Throws<ArgumentException>(() => SyntheticOrderFaultSimulator.Run(observed, 5, [outage with { Attempt = 0 }]));
        foreach (var kind in new[] { SyntheticOrderFaultKind.Delay, SyntheticOrderFaultKind.Timeout,
            SyntheticOrderFaultKind.DroppedEvent, SyntheticOrderFaultKind.MisorderedEvent,
            SyntheticOrderFaultKind.InvalidSchema, SyntheticOrderFaultKind.DownstreamFailure,
            SyntheticOrderFaultKind.PolicyConflict, (SyntheticOrderFaultKind)999 })
        {
            Assert.Throws<ArgumentException>(() => SyntheticOrderFaultSimulator.Run(observed, 5, [
                outage with { Kind = kind }]));
        }
    }

    [Fact]
    public async Task RegisteredFaultSimulationReadsOnlyAuthorizedHistoryWithoutEffects()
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
        await using (var seed = new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B')", setup))
        {
            seed.Parameters.AddWithValue("a", a);
            seed.Parameters.AddWithValue("b", b);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var commerce = new SyntheticCommerce(a, source);
        await commerce.SeedInventoryAsync(product, 5, ct);
        var first = new SyntheticOrderCommand(order, product, 2, Guid.NewGuid(), Guid.NewGuid(), null, Time, FakePaymentMode.Outage);
        await commerce.PlaceAsync(first, ct);
        await commerce.RetryAsync(first with {
            OperationId = Guid.NewGuid(), CausationId = first.OperationId, Payment = FakePaymentMode.Available
        }, ct);
        var before = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(a, source).ReadAsync(order, ct));
        OrderFaultInjection[] plan = [new(2, SyntheticOrderFaultKind.PaymentOutage)];
        var result = Assert.IsType<OrderFaultSimulation>(await new RegisteredOrderFaultSimulator(a, source).RunAsync(order, 5, plan, ct));
        Assert.Equal(a, result.Order.WorkspaceId);
        Assert.Equal(SyntheticOrderState.Pending, result.Latest.SimulatedState);
        Assert.Equal(2, result.Steps.Count); // No third observed attempt; never fabricated.
        Assert.Null(await new RegisteredOrderFaultSimulator(b, source).RunAsync(order, 5, plan, ct));
        Assert.Equal(3, await commerce.ReadStockAsync(product, ct));
        var after = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(a, source).ReadAsync(order, ct));
        Assert.Equal(before.Snapshots.ToArray(), after.Snapshots.ToArray());
        await using var effects = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.demo_payment_attempts),
                   (SELECT count(*) FROM chronicle_gate.outbox)
            """, setup);
        await using var reader = await effects.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(2L, reader.GetInt64(0));
        Assert.Equal(2L, reader.GetInt64(1));
    }
}
