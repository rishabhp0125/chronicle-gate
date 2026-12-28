using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Demo.Tests;

public sealed class SyntheticScenarioControllerTests
{
    [Fact]
    public async Task RealPostgresScenariosVerifyDistinctBoundedWorkspaceFixtures()
    {
        await using var postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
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
        await using var tx = await setup.BeginTransactionAsync(ct);
        Assert.Equal(7, (await new TransactionalOutbox(a).ReadBatchAsync(tx, 100, ct)).Count);
        Assert.Single(await new TransactionalOutbox(b).ReadBatchAsync(tx, 100, ct));
        await tx.RollbackAsync(ct);
    }
}
