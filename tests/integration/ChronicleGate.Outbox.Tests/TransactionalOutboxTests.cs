using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class TransactionalOutboxTests
{
    [Fact]
    public async Task RealPostgresAtomicRollbackScopedRetryAndBoundedReads()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var tenants = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenants.Database.MigrateAsync();
        await using var outboxSchema = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await outboxSchema.Database.MigrateAsync();
        Assert.Contains("20261226000100_InitialOutbox", await outboxSchema.Database.GetAppliedMigrationsAsync());

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using (var setup = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            CREATE TEMP TABLE synthetic_state(workspace_id uuid PRIMARY KEY, changed boolean);
            """, connection))
        {
            setup.Parameters.AddWithValue("a", a);
            setup.Parameters.AddWithValue("b", b);
            await setup.ExecuteNonQueryAsync();
        }
        var first = new TransactionalOutbox(a);
        var second = new TransactionalOutbox(b);
        var record = new OutboxEvent(Guid.NewGuid(), OutboxEventKind.StateChanged, Guid.NewGuid(),
            Guid.NewGuid(), null, new DateTimeOffset(2026,12,26,12,0,0,TimeSpan.Zero));
        await using (var rolledBack = await connection.BeginTransactionAsync())
        {
            await using var state = new NpgsqlCommand(
                "INSERT INTO synthetic_state VALUES (@workspace,true)", connection, rolledBack);
            state.Parameters.AddWithValue("workspace", a);
            await state.ExecuteNonQueryAsync();
            Assert.True(await first.AppendAsync(rolledBack, record));
            await rolledBack.RollbackAsync();
        }
        await using (var probe = await connection.BeginTransactionAsync())
        {
            Assert.Empty(await first.ReadBatchAsync(probe, 1));
            await using var state = new NpgsqlCommand("SELECT count(*) FROM synthetic_state", connection, probe);
            Assert.Equal(0L, (long)(await state.ExecuteScalarAsync())!);
            await probe.CommitAsync();
        }
        var bRecord = record with { Kind = OutboxEventKind.ScenarioCompleted, ResourceId = Guid.NewGuid() };
        await using (var committed = await connection.BeginTransactionAsync())
        {
            await using var state = new NpgsqlCommand(
                "INSERT INTO synthetic_state VALUES (@workspace,true)", connection, committed);
            state.Parameters.AddWithValue("workspace", a);
            await state.ExecuteNonQueryAsync();
            Assert.True(await first.AppendAsync(committed, record));
            Assert.False(await first.AppendAsync(committed, record));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                first.AppendAsync(committed, record with { ResourceId = Guid.NewGuid() }));
            Assert.True(await second.AppendAsync(committed, bRecord)); // same event ID, different workspace
            Assert.True(await first.AppendAsync(committed, record with
                { EventId = Guid.NewGuid(), OccurredAt = record.OccurredAt.AddSeconds(1) }));
            await committed.CommitAsync();
        }
        await using (var read = await connection.BeginTransactionAsync())
        {
            Assert.Equal(record, Assert.Single(await first.ReadBatchAsync(read, 1)));
            Assert.Equal(2, (await first.ReadBatchAsync(read, 100)).Count);
            Assert.Equal(bRecord, Assert.Single(await second.ReadBatchAsync(read, 100)));
            Assert.Empty(await new TransactionalOutbox(Guid.NewGuid()).ReadBatchAsync(read, 1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => first.ReadBatchAsync(read, 101));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                first.AppendAsync(read, record with { Kind = (OutboxEventKind)999 }));
            await using var state = new NpgsqlCommand("SELECT count(*) FROM synthetic_state", connection, read);
            Assert.Equal(1L, (long)(await state.ExecuteScalarAsync())!);
            await read.CommitAsync();
        }
        await using (var denied = await connection.BeginTransactionAsync())
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(() =>
                new TransactionalOutbox(Guid.NewGuid()).AppendAsync(denied, record));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, exception.SqlState);
            await denied.RollbackAsync();
        }
        Assert.Throws<ArgumentException>(() => new TransactionalOutbox(Guid.Empty));
        // Down and up in this disposable database only; tenant migration survives.
        await outboxSchema.GetService<IMigrator>().MigrateAsync("0");
        Assert.Contains("20261224000100_InitialTenantSchema", await tenants.Database.GetAppliedMigrationsAsync());
        await outboxSchema.Database.MigrateAsync();
        Assert.Contains("20261226000100_InitialOutbox", await outboxSchema.Database.GetAppliedMigrationsAsync());
    }
}
