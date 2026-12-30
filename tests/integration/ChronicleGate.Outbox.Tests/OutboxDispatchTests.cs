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

public sealed class OutboxDispatchTests
{
    [Fact]
    public async Task DurableClaimsRetryDeadLetterAndReceiptsAreTenantScoped()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var tenants = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenants.Database.MigrateAsync();
        await using var migration = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync();
        Assert.Contains("20261227000100_OutboxDispatch", await migration.Database.GetAppliedMigrationsAsync());

        await using var first = new NpgsqlConnection(cs);
        await using var second = new NpgsqlConnection(cs);
        await first.OpenAsync();
        await second.OpenAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var evt = new OutboxEvent(Guid.NewGuid(), OutboxEventKind.StateChanged, Guid.NewGuid(),
            Guid.NewGuid(), null, new DateTimeOffset(2026,12,27,0,0,0,TimeSpan.Zero));
        var crashes = evt with { EventId=Guid.NewGuid(), OccurredAt=evt.OccurredAt.AddSeconds(1) };
        var dispatchA = new OutboxDispatch(a);
        var dispatchB = new OutboxDispatch(b);
        await using (var setup = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            CREATE TEMP TABLE effect_count (event_id uuid PRIMARY KEY);
            """, first))
        {
            setup.Parameters.AddWithValue("a",a);
            setup.Parameters.AddWithValue("b",b);
            await setup.ExecuteNonQueryAsync();
        }
        await using (var seed = await first.BeginTransactionAsync())
        {
            Assert.True(await new TransactionalOutbox(a).AppendAsync(seed,evt));
            Assert.True(await new TransactionalOutbox(b).AppendAsync(seed,evt));
            await seed.CommitAsync();
        }

        // Competing concurrent workers cannot claim a locked row, even before commit.
        OutboxClaim claim;
        await using (var t1 = await first.BeginTransactionAsync())
        {
            claim = Assert.Single(await dispatchA.ClaimAsync(t1,1));
            Assert.Equal(1,claim.Attempt);
            await using (var t2 = await second.BeginTransactionAsync())
            {
                Assert.Empty(await dispatchA.ClaimAsync(t2,1));
                await t2.CommitAsync();
            }
            await t1.CommitAsync();
        }
        await using (var t = await second.BeginTransactionAsync())
        {
            Assert.Empty(await dispatchA.ClaimAsync(t,1));
            Assert.False(await dispatchB.AcknowledgeAsync(t,evt.EventId,claim.LeaseToken));
            Assert.False(await dispatchA.AcknowledgeAsync(t,evt.EventId,Guid.NewGuid()));
            Assert.True(await dispatchA.RetryAsync(t,evt.EventId,claim.LeaseToken,300));
            Assert.Empty(await dispatchA.ClaimAsync(t,1));
            Assert.False(await dispatchA.AcknowledgeAsync(t,evt.EventId,claim.LeaseToken));
            await t.CommitAsync();
        }
        // Advance only disposable database fixture clocks, avoiding test sleeps.
        async Task SetDueAsync(Guid eventId, bool lease)
        {
            var sql = lease
                ? "UPDATE chronicle_gate.outbox SET lease_until=statement_timestamp()-interval '1 second' WHERE workspace_id=@a AND event_id=@event"
                : "UPDATE chronicle_gate.outbox SET available_at=statement_timestamp()-interval '1 second' WHERE workspace_id=@a AND event_id=@event";
            await using var command = new NpgsqlCommand(sql,first);
            command.Parameters.AddWithValue("a",a);
            command.Parameters.AddWithValue("event",eventId);
            Assert.Equal(1,await command.ExecuteNonQueryAsync());
        }
        await SetDueAsync(evt.EventId,false);
        for (var attempt=2; attempt<=OutboxDispatch.MaxAttempts; attempt++)
        {
            await using (var t = await first.BeginTransactionAsync())
            {
                var next = Assert.Single(await dispatchA.ClaimAsync(t,1));
                Assert.Equal(attempt,next.Attempt);
                Assert.NotEqual(claim.LeaseToken,next.LeaseToken);
                Assert.False(await dispatchA.AcknowledgeAsync(t,evt.EventId,claim.LeaseToken));
                Assert.True(await dispatchA.RetryAsync(t,evt.EventId,next.LeaseToken,1));
                await t.CommitAsync();
            }
            await SetDueAsync(evt.EventId,false);
        }
        await using (var t = await first.BeginTransactionAsync())
        {
            Assert.Empty(await dispatchA.ClaimAsync(t,100));
            await using var dead = new NpgsqlCommand("""
                SELECT dead_at IS NOT NULL AND delivered_at IS NULL FROM chronicle_gate.outbox
                WHERE workspace_id=@a AND event_id=@event
                """,first,t);
            dead.Parameters.AddWithValue("a",a);
            dead.Parameters.AddWithValue("event",evt.EventId);
            Assert.Equal(true,await dead.ExecuteScalarAsync());
            var other = Assert.Single(await dispatchB.ClaimAsync(t,1));
            Assert.True(await dispatchB.AcknowledgeAsync(t,evt.EventId,other.LeaseToken));
            Assert.False(await dispatchB.AcknowledgeAsync(t,evt.EventId,other.LeaseToken));
            Assert.Empty(await dispatchB.ClaimAsync(t,1));
            Assert.True(await new TransactionalOutbox(a).AppendAsync(t,crashes));
            await t.CommitAsync();
        }
        for (var attempt=1; attempt<=OutboxDispatch.MaxAttempts; attempt++)
        {
            await using (var t = await first.BeginTransactionAsync())
            {
                var next = Assert.Single(await dispatchA.ClaimAsync(t,1));
                Assert.Equal(crashes.EventId,next.Event.EventId);
                Assert.Equal(attempt,next.Attempt);
                await t.CommitAsync();
            }
            await SetDueAsync(crashes.EventId,true);
        }
        await using (var t = await first.BeginTransactionAsync())
        {
            Assert.Empty(await dispatchA.ClaimAsync(t,1)); // exhausted expired lease goes dead
            await using var probe = new NpgsqlCommand("""
                SELECT dead_at IS NOT NULL AND lease_token IS NULL FROM chronicle_gate.outbox
                WHERE workspace_id=@a AND event_id=@event
                """,first,t);
            probe.Parameters.AddWithValue("a",a);
            probe.Parameters.AddWithValue("event",crashes.EventId);
            Assert.Equal(true,await probe.ExecuteScalarAsync());
            Assert.True(await dispatchA.TryRecordReceiptAsync(t,evt.EventId,"projector"));
            await using var effect = new NpgsqlCommand("INSERT INTO effect_count VALUES (@event)",first,t);
            effect.Parameters.AddWithValue("event",evt.EventId);
            await effect.ExecuteNonQueryAsync();
            await t.RollbackAsync();
        }
        // Receipt rolls back with a database effect and is transactionally idempotent.
        await using (var t = await first.BeginTransactionAsync())
        {
            Assert.True(await dispatchA.TryRecordReceiptAsync(t,evt.EventId,"projector"));
            await using var effect = new NpgsqlCommand("INSERT INTO effect_count VALUES (@event)",first,t);
            effect.Parameters.AddWithValue("event",evt.EventId);
            await effect.ExecuteNonQueryAsync();
            Assert.False(await dispatchA.TryRecordReceiptAsync(t,evt.EventId,"projector"));
            Assert.True(await dispatchB.TryRecordReceiptAsync(t,evt.EventId,"projector"));
            await t.CommitAsync();
        }
        await using (var t = await second.BeginTransactionAsync())
        {
            Assert.False(await dispatchA.TryRecordReceiptAsync(t,evt.EventId,"projector"));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>dispatchA.ClaimAsync(t,101));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>dispatchA.RetryAsync(t,evt.EventId,claim.LeaseToken,0));
            await Assert.ThrowsAsync<ArgumentException>(()=>dispatchA.TryRecordReceiptAsync(t,evt.EventId,"bad key"));
            var missing = await Assert.ThrowsAsync<PostgresException>(()=>
                new OutboxDispatch(Guid.NewGuid()).TryRecordReceiptAsync(t,evt.EventId,"projector"));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation,missing.SqlState);
            await t.RollbackAsync();
        }
        // Upgrade a real pre-consumer-trace receipt on a traced producer. The old
        // receipt remains unknown; replay never fabricates historical evidence.
        await migration.GetService<IMigrator>().MigrateAsync("20261230000100_OutboxTrace");
        var legacyProducer = TraceEnvelope.Start();
        var legacy = evt with { EventId = Guid.NewGuid(), CorrelationId = legacyProducer.CorrelationId,
            TraceParent = legacyProducer.Headers()[TraceEnvelope.TraceParentHeader] };
        await using (var t = await first.BeginTransactionAsync())
        {
            Assert.True(await new TransactionalOutbox(a).AppendAsync(t, legacy));
            await using var old = new NpgsqlCommand("""
                INSERT INTO chronicle_gate.outbox_receipts (workspace_id,event_id,consumer_key)
                VALUES (@w,@e,'old-consumer')
                """, first, t);
            old.Parameters.AddWithValue("w",a);
            old.Parameters.AddWithValue("e",legacy.EventId);
            Assert.Equal(1,await old.ExecuteNonQueryAsync());
            await t.CommitAsync();
        }
        await migration.Database.MigrateAsync();
        Assert.Contains("20261230000200_OutboxReceiptTrace", await migration.Database.GetAppliedMigrationsAsync());
        await using (var t = await first.BeginTransactionAsync())
        {
            Assert.False(await dispatchA.TryRecordReceiptAsync(t,legacy.EventId,"old-consumer"));
            Assert.True(await dispatchA.TryRecordReceiptAsync(t,legacy.EventId,"new-consumer"));
            await using var probe = new NpgsqlCommand("""
                SELECT consumer_key,consumer_trace_parent FROM chronicle_gate.outbox_receipts
                WHERE workspace_id=@w AND event_id=@e ORDER BY consumer_key
                """,first,t);
            probe.Parameters.AddWithValue("w",a);
            probe.Parameters.AddWithValue("e",legacy.EventId);
            await using (var rows = await probe.ExecuteReaderAsync())
            {
                Assert.True(await rows.ReadAsync());
                Assert.Equal("new-consumer",rows.GetString(0));
                var child = rows.GetString(1);
                Assert.StartsWith("00-" + legacyProducer.TraceId.ToHexString() + "-",child);
                Assert.NotEqual(legacy.TraceParent,child);
                Assert.True(await rows.ReadAsync());
                Assert.Equal("old-consumer",rows.GetString(0));
                Assert.True(rows.IsDBNull(1));
                Assert.False(await rows.ReadAsync());
            }
            await t.CommitAsync();
        }
        await migration.GetService<IMigrator>().MigrateAsync("20261226000100_InitialOutbox");
        await migration.Database.MigrateAsync();
        Assert.Contains("20261227000100_OutboxDispatch",await migration.Database.GetAppliedMigrationsAsync());
    }
}
