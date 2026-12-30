using ChronicleGate.DeveloperSdk;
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
        await outboxSchema.GetService<IMigrator>().MigrateAsync("20261228000100_OutboxEventCounts");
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
        // Upgrade a real pre-tracing row in a third workspace, not just a newly inserted null.
        var legacyWorkspace = Guid.NewGuid();
        var legacyEvent = Guid.NewGuid();
        await using (var seedLegacy = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@w,'Legacy');
            INSERT INTO chronicle_gate.outbox
                (workspace_id,event_id,event_kind,resource_id,correlation_id,occurred_at)
            VALUES (@w,@e,'StateChanged',@e,@e,statement_timestamp());
            """, connection))
        {
            seedLegacy.Parameters.AddWithValue("w", legacyWorkspace);
            seedLegacy.Parameters.AddWithValue("e", legacyEvent);
            await seedLegacy.ExecuteNonQueryAsync();
        }
        await outboxSchema.Database.MigrateAsync();
        Assert.Contains("20261230000100_OutboxTrace", await outboxSchema.Database.GetAppliedMigrationsAsync());
        await using (var legacyRead = await connection.BeginTransactionAsync())
        {
            var old = Assert.Single(await new TransactionalOutbox(legacyWorkspace).ReadBatchAsync(legacyRead, 1));
            Assert.Equal(legacyEvent, old.EventId);
            Assert.Null(old.TraceParent);
            Assert.False(old.TryContinueTrace(out _));
            await legacyRead.CommitAsync();
        }
        await using (var rejected = await connection.BeginTransactionAsync())
        {
            await using var malformed = new NpgsqlCommand("""
                UPDATE chronicle_gate.outbox SET trace_parent='untrusted baggage' WHERE workspace_id=@w
                """, connection, rejected);
            malformed.Parameters.AddWithValue("w", legacyWorkspace);
            var error = await Assert.ThrowsAsync<PostgresException>(() => malformed.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            await rejected.RollbackAsync();
        }
        var first = new TransactionalOutbox(a);
        var second = new TransactionalOutbox(b);
        var trace = TraceEnvelope.Start(recorded: true);
        var record = new OutboxEvent(Guid.NewGuid(), OutboxEventKind.StateChanged, Guid.NewGuid(),
            trace.CorrelationId, null, new DateTimeOffset(2026,12,26,12,0,0,TimeSpan.Zero),
            trace.Headers()[TraceEnvelope.TraceParentHeader]);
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
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                first.AppendAsync(committed, record with { TraceParent = TraceEnvelope.Start().Headers()[TraceEnvelope.TraceParentHeader] }));
            Assert.True(await second.AppendAsync(committed, bRecord)); // same event ID, different workspace
            Assert.True(await first.AppendAsync(committed, record with
                { EventId = Guid.NewGuid(), OccurredAt = record.OccurredAt.AddSeconds(1), TraceParent = null }));
            await committed.CommitAsync();
        }
        await using (var read = await connection.BeginTransactionAsync())
        {
            Assert.Equal(record, Assert.Single(await first.ReadBatchAsync(read, 1)));
            var rows = await first.ReadBatchAsync(read, 100);
            Assert.Equal(2, rows.Count);
            Assert.False(rows[1].TryContinueTrace(out var legacy));
            Assert.Null(legacy);
            Assert.True(rows[0].TryContinueTrace(out var child));
            Assert.Equal(trace.TraceId, child!.TraceId);
            Assert.Equal(trace.SpanId, child.ParentSpanId);
            Assert.Equal(record.EventId, child.CausationId);
            Assert.Equal(bRecord, Assert.Single(await second.ReadBatchAsync(read, 100)));
            Assert.Empty(await new TransactionalOutbox(Guid.NewGuid()).ReadBatchAsync(read, 1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => first.ReadBatchAsync(read, 101));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                first.AppendAsync(read, record with { Kind = (OutboxEventKind)999 }));
            foreach (var invalid in new[] { "", "arbitrary baggage", "00-" + new string('0',32) + "-0123456789abcdef-01",
                         "00-0123456789abcdef0123456789abcdef-0000000000000000-00",
                         record.TraceParent! + ",duplicate", record.TraceParent![..53] + "ff" })
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    first.AppendAsync(read, record with { EventId = Guid.NewGuid(), TraceParent = invalid }));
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
        Assert.Contains("20261230000100_OutboxTrace", await outboxSchema.Database.GetAppliedMigrationsAsync());
    }
}
