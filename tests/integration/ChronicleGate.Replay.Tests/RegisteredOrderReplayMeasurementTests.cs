using System.Diagnostics;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;
using Xunit.Abstractions;

namespace ChronicleGate.Replay.Tests;

/// <summary>
/// Bounded sequential measurement of the registered synthetic order replay API.
/// Includes each PostgreSQL history read/reducer call, excludes database setup,
/// assertions, and output; not an HTTP or production capacity benchmark.
/// </summary>
public sealed class RegisteredOrderReplayMeasurementTests(ITestOutputHelper output)
{
    private const int Trials = 2;
    private const int SamplesPerMode = 8;
    private static readonly DateTimeOffset Time = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RepeatedRegisteredReplayMeasuresAndPreservesCommittedEvidence()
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

        var workspace = Guid.NewGuid();
        var foreignWorkspace = Guid.NewGuid();
        var product = Guid.NewGuid();
        var order = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'Replay fixture'),(@b,'Other fixture')", setup))
        {
            seed.Parameters.AddWithValue("a", workspace);
            seed.Parameters.AddWithValue("b", foreignWorkspace);
            await seed.ExecuteNonQueryAsync(ct);
        }

        var commerce = new SyntheticCommerce(workspace, source);
        Assert.True(await commerce.SeedInventoryAsync(product, 5, ct));
        var first = new SyntheticOrderCommand(order, product, 2, Guid.NewGuid(), Guid.NewGuid(), null, Time, FakePaymentMode.Outage);
        var second = first with { OperationId = Guid.NewGuid(), CausationId = first.OperationId, OccurredAt = Time.AddSeconds(1) };
        var third = second with { OperationId = Guid.NewGuid(), CausationId = second.OperationId, OccurredAt = Time.AddSeconds(2), Payment = FakePaymentMode.Available };
        Assert.Equal(SyntheticOrderState.Pending, (await commerce.PlaceAsync(first, ct)).State);
        Assert.Equal(SyntheticOrderState.Pending, (await commerce.RetryAsync(second, ct)).State);
        Assert.Equal(SyntheticOrderState.Paid, (await commerce.RetryAsync(third, ct)).State);
        Assert.Equal(3, await commerce.ReadStockAsync(product, ct));

        var repository = new OrderHistoryRepository(workspace, source);
        var before = Assert.IsType<OrderReplayHistory>(await repository.ReadAsync(order, ct));
        Assert.Equal(SyntheticOrderState.Paid, before.Latest.State);
        Assert.Equal(2, before.Latest.ConsumedUnits);
        Assert.Equal(3, before.Attempts.ToArray().Length);

        var replay = new RegisteredOrderReplay(workspace, source);
        var foreign = new RegisteredOrderReplay(foreignWorkspace, source);
        Assert.Null(await foreign.FullAsync(order, 5, ct));
        Assert.Null(await foreign.SelectiveAsync(order, 2, 3, 1, ct));

        // Expected states are fixed by the fixture, not computed by another call
        // to the implementation under test. All recorded evidence IDs are synthetic.
        SandboxReplayStep[] fullSteps =
        [
            new(1, first.OperationId, first.OccurredAt, FakePaymentMode.Outage,
                5, 5, SyntheticOrderState.Pending, 0, SyntheticOrderState.Pending, 0),
            new(2, second.OperationId, second.OccurredAt, FakePaymentMode.Outage,
                5, 5, SyntheticOrderState.Pending, 0, SyntheticOrderState.Pending, 0),
            new(3, third.OperationId, third.OccurredAt, FakePaymentMode.Available,
                5, 3, SyntheticOrderState.Paid, 2, SyntheticOrderState.Paid, 2)
        ];
        var changedStep = new SandboxReplayStep(3, third.OperationId, third.OccurredAt,
            FakePaymentMode.Available, 1, 1, SyntheticOrderState.SoldOut, 0, SyntheticOrderState.Paid, 2);

        void CheckFull(SandboxOrderReplay? value)
        {
            var actual = Assert.IsType<SandboxOrderReplay>(value);
            Assert.Equal(SandboxReplayMode.Full, actual.Mode);
            Assert.Equal(before.Order, actual.Order);
            Assert.Null(actual.AnchorAttempt);
            Assert.Null(actual.ObservedAnchorEventId);
            Assert.Equal(5, actual.AssumedInitialStock);
            Assert.Equal(CounterfactualOrderSimulator.Version, actual.ReducerVersion);
            Assert.Equal(fullSteps, actual.Steps.ToArray());
            Assert.All(actual.Steps, step => Assert.False(step.OutcomeChanged));
            Assert.Equal(0, actual.Latest.ConsumptionDifference);
        }

        void CheckSelective(SandboxOrderReplay? value)
        {
            var actual = Assert.IsType<SandboxOrderReplay>(value);
            Assert.Equal(SandboxReplayMode.Selective, actual.Mode);
            Assert.Equal(before.Order, actual.Order);
            Assert.Equal(2, actual.AnchorAttempt);
            Assert.Equal(second.OperationId, actual.ObservedAnchorEventId);
            Assert.Equal(1, actual.AssumedInitialStock);
            Assert.Equal(CounterfactualOrderSimulator.Version, actual.ReducerVersion);
            Assert.Equal(changedStep, Assert.Single(actual.Steps));
            Assert.True(actual.Latest.OutcomeChanged);
            Assert.Equal(-2, actual.Latest.ConsumptionDifference);
        }

        // One unmeasured warm-up per mode; repeated trials are intentionally
        // sequential against the same small, committed three-attempt history.
        CheckFull(await replay.FullAsync(order, 5, ct));
        CheckSelective(await replay.SelectiveAsync(order, 2, 3, 1, ct));
        var trials = new List<(double[] Full, double[] Selective)>(Trials);
        for (var trial = 0; trial < Trials; trial++)
        {
            var fullLatency = new double[SamplesPerMode];
            var selectiveLatency = new double[SamplesPerMode];
            for (var sample = 0; sample < SamplesPerMode; sample++)
            {
                var start = Stopwatch.GetTimestamp();
                var full = await replay.FullAsync(order, 5, ct);
                fullLatency[sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                CheckFull(full);

                start = Stopwatch.GetTimestamp();
                var selective = await replay.SelectiveAsync(order, 2, 3, 1, ct);
                selectiveLatency[sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                CheckSelective(selective);
            }
            trials.Add((fullLatency, selectiveLatency));
        }

        // Replay must never modify order state, inventory, payment receipts or
        // outbox events. Scope denied to the other workspace throughout.
        Assert.Null(await foreign.FullAsync(order, 5, ct));
        Assert.Null(await foreign.SelectiveAsync(order, 2, 3, 1, ct));
        var after = Assert.IsType<OrderReplayHistory>(await repository.ReadAsync(order, ct));
        Assert.Equal(before.Order, after.Order);
        Assert.Equal(before.Attempts.ToArray(), after.Attempts.ToArray());
        Assert.Equal(before.Snapshots.ToArray(), after.Snapshots.ToArray());
        Assert.Equal(3, await commerce.ReadStockAsync(product, ct));
        await using (var counts = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.demo_orders WHERE workspace_id=@w),
                   (SELECT count(*) FROM chronicle_gate.demo_payment_attempts WHERE workspace_id=@w),
                   (SELECT count(*) FROM chronicle_gate.outbox WHERE workspace_id=@w)
            """, setup))
        {
            counts.Parameters.AddWithValue("w", workspace);
            await using var row = await counts.ExecuteReaderAsync(ct);
            Assert.True(await row.ReadAsync(ct));
            Assert.Equal(1L, row.GetInt64(0));
            Assert.Equal(3L, row.GetInt64(1));
            Assert.Equal(3L, row.GetInt64(2));
        }

        // Report aggregates only after every replay and no-side-effect assertion
        // passed. No secrets, IDs, timings per record or latency SLA.
        Assert.Equal(Trials, trials.Count);
        for (var i = 0; i < trials.Count; i++)
        {
            Report(i + 1, "full_baseline", trials[i].Full, replayedSteps: 3);
            Report(i + 1, "selective_alternative", trials[i].Selective, replayedSteps: 1);
        }
    }

    private void Report(int trial, string mode, double[] latency, int replayedSteps)
    {
        Assert.Equal(SamplesPerMode, latency.Length);
        Assert.All(latency, elapsed => Assert.True(double.IsFinite(elapsed) && elapsed >= 0));
        output.WriteLine(FormattableString.Invariant(
            $"CG_REPLAY_MEASURE trial={trial} mode={mode} input_attempts=3 replayed_steps={replayedSteps} samples={latency.Length} errors=0 avg_ms={latency.Average():F6} min_ms={latency.Min():F6} max_ms={latency.Max():F6}"));
    }
}
