using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Replay.Tests;

public sealed class OrderFaultScenarioTests
{
    private static readonly DateTimeOffset Time = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static OrderReplayHistory History()
    {
        var order = new ReplayOrderIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2);
        var correlation = Guid.NewGuid();
        RecordedAttempt Attempt(int n, FakePaymentMode mode, SyntheticOrderState outcome) =>
            new(n, n > 1, mode, outcome, new(Guid.NewGuid(), OutboxEventKind.StateChanged,
                order.OrderId, correlation, null, Time));
        return SyntheticOrderReducer.Reconstruct(order, [
            Attempt(1, FakePaymentMode.Outage, SyntheticOrderState.Pending),
            Attempt(2, FakePaymentMode.Outage, SyntheticOrderState.Pending),
            Attempt(3, FakePaymentMode.Available, SyntheticOrderState.Paid)]);
    }

    private static OrderFaultScenarioCase Outage() => new(Guid.NewGuid(), 5,
        [new(3, SyntheticOrderFaultKind.PaymentOutage)], [
            new(1, SyntheticOrderState.Pending, 0, 5, false, false, false),
            new(2, SyntheticOrderState.Pending, 0, 5, false, false, false),
            new(3, SyntheticOrderState.Exhausted, 0, 5, true, false, false)]);

    private static OrderFaultScenarioCase Recovery() => new(Guid.NewGuid(), 5,
        [new(1, SyntheticOrderFaultKind.PaymentRecovery), new(3, SyntheticOrderFaultKind.PaymentOutage)], [
            new(1, SyntheticOrderState.Paid, 2, 3, true, false, false),
            new(2, SyntheticOrderState.Paid, 2, 3, false, false, true),
            new(3, SyntheticOrderState.Paid, 2, 3, false, false, true)]);

    private static OrderFaultScenarioCase Duplicate() => new(Guid.NewGuid(), 5,
        [new(3, SyntheticOrderFaultKind.DuplicateEvent)], [
            new(1, SyntheticOrderState.Pending, 0, 5, false, false, false),
            new(2, SyntheticOrderState.Pending, 0, 5, false, false, false),
            new(3, SyntheticOrderState.Paid, 2, 3, true, true, false)]);

    [Fact]
    public void ReusableCasesAssertCompleteWindowAndRetainOriginalEvidenceDeterministically()
    {
        var history = History();
        OrderFaultScenarioCase[] cases = [Outage(), Recovery(), Duplicate()];
        var run = OrderFaultScenarioRunner.Run(history.Order.WorkspaceId, history, cases);
        var repeat = OrderFaultScenarioRunner.Run(history.Order.WorkspaceId, history, cases);
        Assert.True(run.Passed);
        Assert.Equal(history.Order, run.Order);
        Assert.Equal(OrderFaultScenarioRunner.Version, run.SuiteVersion);
        Assert.Equal(SyntheticOrderFaultSimulator.Version, run.SimulatorVersion);
        Assert.Equal(cases.Select(x => x.CaseId).ToArray(), run.Cases.Select(x => x.CaseId).ToArray());
        Assert.All(run.Cases, result =>
        {
            Assert.True(result.Passed);
            Assert.Equal(3, result.Assertions.Count);
            Assert.Equal(history.Snapshots.Select(x => x.Evidence.EventId).ToArray(),
                result.Assertions.Select(x => x.Actual.ObservedEventId).ToArray());
            Assert.All(result.Assertions, a =>
            {
                Assert.Empty(a.Differences);
                Assert.Equal(Time, a.Actual.RecordedOccurredAt);
            });
        });
        Assert.True(run.Cases[1].Assertions[2].Actual.SkippedAfterTerminal);
        Assert.True(run.Cases[2].Assertions[2].Actual.DuplicateIgnored);
        for (var i = 0; i < cases.Length; i++)
            Assert.Equal(run.Cases[i].Assertions.Select(x => x.Actual).ToArray(),
                repeat.Cases[i].Assertions.Select(x => x.Actual).ToArray());
        Assert.Equal(SyntheticOrderState.Paid, history.Latest.State);
    }

    [Fact]
    public void WrongIndependentExpectationsFailWithAllDifferencesAndDoNotSkipOtherCases()
    {
        var history = History();
        var good = Outage();
        var wrong = Duplicate();
        // Last actual row: Paid, 2 units, stock 3, fault and duplicate true, skipped false.
        wrong = wrong with { ExpectedSteps = [
            wrong.ExpectedSteps[0], wrong.ExpectedSteps[1],
            new(3, SyntheticOrderState.Exhausted, 0, 5, false, false, true)] };
        var run = OrderFaultScenarioRunner.Run(history.Order.WorkspaceId, history, [wrong, good]);
        Assert.False(run.Passed);
        Assert.False(run.Cases[0].Passed);
        Assert.True(run.Cases[1].Passed);
        Assert.True(run.Cases[0].Assertions[0].Passed);
        var failed = run.Cases[0].Assertions[2];
        Assert.False(failed.Passed);
        Assert.Equal(Enum.GetValues<OrderFaultAssertionField>(), failed.Differences.ToArray());
        Assert.Equal(SyntheticOrderState.Exhausted, failed.Expected.State);
        Assert.Equal(SyntheticOrderState.Paid, failed.Actual.SimulatedState);
        Assert.Equal(history.Latest.Evidence.EventId, failed.Actual.ObservedEventId);
    }

    [Fact]
    public void RejectsWrongScopeInvalidBoundsUnsupportedFaultsAndIncompleteExpectations()
    {
        var history = History();
        var scope = history.Order.WorkspaceId;
        var valid = Outage();
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(Guid.NewGuid(), history, [valid]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(Guid.Empty, history, [valid]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history, []));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history, [valid, valid]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            Enumerable.Range(0, OrderFaultScenarioRunner.MaxCases + 1).Select(_ => Outage()).ToArray()));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { CaseId = Guid.Empty }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { AssumedInitialStock = SyntheticCommerce.MaxInitialStock + 1 }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { Injections = [new(3, SyntheticOrderFaultKind.Timeout)] }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { Injections = [new(4, SyntheticOrderFaultKind.PaymentOutage)] }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { Injections = [valid.Injections[0], valid.Injections[0]] }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { ExpectedSteps = [valid.ExpectedSteps[2]] }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { ExpectedSteps = valid.ExpectedSteps.Reverse().ToArray() }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { ExpectedSteps = [valid.ExpectedSteps[0], valid.ExpectedSteps[1],
                valid.ExpectedSteps[2] with { State = (SyntheticOrderState)999 }] }]));
        Assert.Throws<ArgumentException>(() => OrderFaultScenarioRunner.Run(scope, history,
            [valid with { ExpectedSteps = [valid.ExpectedSteps[0], valid.ExpectedSteps[1],
                valid.ExpectedSteps[2] with { ConsumedUnits = -1 }] }]));
    }

    [Fact]
    public async Task RegisteredSuiteUsesOneScopedHistoryAndDoesNotChangeStockOrReceipts()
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
        var retry = first with { OperationId = Guid.NewGuid(), CausationId = first.OperationId };
        await commerce.RetryAsync(retry, ct);
        await commerce.RetryAsync(retry with {
            OperationId = Guid.NewGuid(), CausationId = retry.OperationId, Payment = FakePaymentMode.Available
        }, ct);
        OrderFaultScenarioCase[] cases = [Outage(), Recovery(), Duplicate()];
        var before = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(a, source).ReadAsync(order, ct));
        var result = Assert.IsType<OrderFaultSuiteResult>(
            await new RegisteredOrderFaultScenarioRunner(a, source).RunAsync(order, cases, ct));
        Assert.True(result.Passed);
        Assert.Null(await new RegisteredOrderFaultScenarioRunner(b, source).RunAsync(order, cases, ct));
        Assert.Null(await new RegisteredOrderFaultScenarioRunner(a, source).RunAsync(Guid.NewGuid(), cases, ct));
        Assert.Equal(3, await commerce.ReadStockAsync(product, ct));
        var after = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(a, source).ReadAsync(order, ct));
        Assert.Equal(before.Snapshots.ToArray(), after.Snapshots.ToArray());
        await using var effects = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.demo_payment_attempts),
                   (SELECT count(*) FROM chronicle_gate.outbox)
            """, setup);
        await using var reader = await effects.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(3L, reader.GetInt64(0));
        Assert.Equal(3L, reader.GetInt64(1));
    }
}
