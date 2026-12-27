using ChronicleGate.EventProcessor;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class AuditJournalTests
{
    [Fact]
    public async Task RealPostgresConcurrentTenantJournalDetectsPrivilegedTampering()
    {
        await using var container=new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        string cs=container.GetConnectionString();
        await using var tenant=new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync();
        await using var migration=new AuditMigrationContext(AuditMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync();
        var a=Guid.NewGuid(); var b=Guid.NewGuid(); var actor=Guid.NewGuid();
        await using var conn=new NpgsqlConnection(cs); await conn.OpenAsync();
        await using (var seed=new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name) VALUES (@a,@actor,'human','Synthetic');
            """,conn))
        {
            seed.Parameters.AddWithValue("a",a); seed.Parameters.AddWithValue("b",b); seed.Parameters.AddWithValue("actor",actor);
            await seed.ExecuteNonQueryAsync();
        }
        var journal=new AuditJournal(a); var other=new AuditJournal(b);
        var item=new AuditEvent(Guid.NewGuid(),AuditKind.AccessDecision,AuditOutcome.Denied,actor,Guid.NewGuid(),Guid.NewGuid(),
            Guid.NewGuid(),null,"abcdef00000000000000000000000001","abcdef0000000001",DateTimeOffset.UtcNow.AddTicks(3));
        Assert.Equal(new AuditVerification(AuditIntegrity.Verified,0),await VerifyAsync(journal));
        Assert.True(await AppendAsync(journal,item));
        Assert.False(await AppendAsync(journal,item with { OccurredAt=item.OccurredAt.ToOffset(TimeSpan.FromHours(3)) }));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>AppendAsync(journal,item with { Outcome=AuditOutcome.Allowed }));
        await Assert.ThrowsAsync<ArgumentException>(()=>AppendAsync(journal,item with { TraceId="private-text" }));
        // Same event ID is independent in another workspace, but foreign actor references are denied.
        await Assert.ThrowsAsync<PostgresException>(()=>AppendAsync(other,item));
        Assert.True(await AppendAsync(other,item with { ActorId=null }));
        await using (var rollback=await conn.BeginTransactionAsync())
        {
            Assert.True(await journal.AppendAsync(rollback,item with { EventId=Guid.NewGuid() }));
            await rollback.RollbackAsync();
        }
        Assert.Equal(new AuditVerification(AuditIntegrity.Verified,1),await VerifyAsync(journal));
        // Distinct transactions race for the same workspace head, including a duplicate event.
        var duplicate=item with { EventId=Guid.NewGuid() };
        var writes=Enumerable.Range(0,6).Select(_=>AppendAsync(journal,item with { EventId=Guid.NewGuid() }))
            .Concat([AppendAsync(journal,duplicate),AppendAsync(journal,duplicate)]);
        var results=await Task.WhenAll(writes);
        Assert.Equal(7,results.Count(x=>x));
        Assert.Equal(new AuditVerification(AuditIntegrity.Verified,8),await VerifyAsync(journal));
        Assert.Equal(new AuditVerification(AuditIntegrity.LimitExceeded,0),await VerifyAsync(journal,2));
        Assert.Equal(new AuditVerification(AuditIntegrity.Verified,1),await VerifyAsync(other));
        Assert.Equal(AuditIntegrity.Invalid,(await VerifyAsync(new AuditJournal(Guid.NewGuid()))).Integrity);

        // Ordinary UPDATE is rejected. A privileged owner can disable this trigger;
        // the chain must detect its changed metadata without modifying the other tenant.
        await using (var denied=new NpgsqlCommand("UPDATE chronicle_gate.audit_records SET outcome=1 WHERE workspace_id=@a AND sequence=1",conn))
        {
            denied.Parameters.AddWithValue("a",a);
            await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteNonQueryAsync());
        }
        await using (var tamper=new NpgsqlCommand("""
            ALTER TABLE chronicle_gate.audit_records DISABLE TRIGGER audit_records_append_only;
            UPDATE chronicle_gate.audit_records SET outcome=1 WHERE workspace_id=@a AND sequence=1;
            ALTER TABLE chronicle_gate.audit_records ENABLE TRIGGER audit_records_append_only;
            """,conn))
        {
            tamper.Parameters.AddWithValue("a",a); await tamper.ExecuteNonQueryAsync();
        }
        Assert.Equal(AuditIntegrity.Invalid,(await VerifyAsync(journal)).Integrity);
        Assert.Equal(new AuditVerification(AuditIntegrity.Verified,1),await VerifyAsync(other));
        // Privileged deletion of the final record is detected by the retained head anchor.
        await using (var truncate=new NpgsqlCommand("""
            ALTER TABLE chronicle_gate.audit_records DISABLE TRIGGER audit_records_append_only;
            DELETE FROM chronicle_gate.audit_records WHERE workspace_id=@b;
            ALTER TABLE chronicle_gate.audit_records ENABLE TRIGGER audit_records_append_only;
            """,conn))
        {
            truncate.Parameters.AddWithValue("b",b); await truncate.ExecuteNonQueryAsync();
        }
        Assert.Equal(AuditIntegrity.Invalid,(await VerifyAsync(other)).Integrity);
        // Independent migration is reversible for disposable environments.
        await migration.GetService<IMigrator>().MigrateAsync("0");
        await migration.Database.MigrateAsync();
        Assert.Equal(new AuditVerification(AuditIntegrity.Verified,0),await VerifyAsync(journal));

        async Task<bool> AppendAsync(AuditJournal j,AuditEvent value)
        {
            await using var connection=new NpgsqlConnection(cs); await connection.OpenAsync();
            await using var tx=await connection.BeginTransactionAsync();
            var appended=await j.AppendAsync(tx,value); await tx.CommitAsync(); return appended;
        }
        async Task<AuditVerification> VerifyAsync(AuditJournal j,int max=AuditJournal.MaxVerificationRecords)
        {
            await using var connection=new NpgsqlConnection(cs); await connection.OpenAsync();
            await using var tx=await connection.BeginTransactionAsync();
            var verdict=await j.VerifyAsync(tx,max); await tx.CommitAsync(); return verdict;
        }
    }
}
