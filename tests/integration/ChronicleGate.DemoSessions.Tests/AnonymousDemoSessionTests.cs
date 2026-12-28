using System.Security.Cryptography;
using System.Text.Json;
using ChronicleGate.DemoSessions;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.DemoSessions.Tests;

public sealed class AnonymousDemoSessionTests
{
    [Fact]
    public async Task AdmissionAndActionsAreBoundedAndWorkspaceProofCannotCrossSessions()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct=deadline.Token;
        await using var container=new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync(ct);
        var cs=container.GetConnectionString();
        await using var tenant=new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>()
            .UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var migration=new DemoSessionMigrationContext(DemoSessionMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync(ct);
        await using var database=NpgsqlDataSource.Create(cs);
        var store=new AnonymousDemoSessions(database);
        var otherStore=new AnonymousDemoSessions(database);
        var operatorWorkspace=Guid.NewGuid();
        await using (var conn=await database.OpenConnectionAsync(ct))
        await using (var seed=new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@w,'Operator')",conn))
        {
            seed.Parameters.AddWithValue("w",operatorWorkspace);
            await seed.ExecuteNonQueryAsync(ct);
        }

        var first=await Task.WhenAll(Enumerable.Range(0,12).Select(i=>
            (i%2==0?store:otherStore).TryCreateAsync(ct)));
        Assert.Equal(4,first.Count(x=>x.Status==DemoAdmission.Issued));
        Assert.Equal(8,first.Count(x=>x.Status==DemoAdmission.RateLimited));
        var leases=first.Where(x=>x.Session is not null).Select(x=>x.Session!).ToArray();
        Assert.Equal(4,leases.Select(x=>x.Scope.WorkspaceId).Distinct().Count());
        Assert.All(leases,x=>Assert.NotEqual(operatorWorkspace,x.Scope.WorkspaceId));
        var a=leases[0];
        var b=leases[1];
        Assert.Equal(a.Scope,await otherStore.AuthenticateAsync(a.Scope.SessionId,a.Secret,ct));
        Assert.Null(await store.AuthenticateAsync(a.Scope.SessionId,b.Secret,ct));
        Assert.Null(await store.AuthenticateAsync(Guid.NewGuid(),a.Secret,ct));
        Assert.Null(await store.AuthenticateAsync(a.Scope.SessionId,"not-a-secret",ct));
        Assert.DoesNotContain(a.Secret,JsonSerializer.Serialize(a));
        Assert.DoesNotContain(a.Secret,a.ToString()!);
        await using (var conn=await database.OpenConnectionAsync(ct))
        await using (var query=new NpgsqlCommand("""
            SELECT proof_digest,(SELECT count(*) FROM chronicle_gate.identities WHERE workspace_id=@w),
                (SELECT count(*) FROM chronicle_gate.roles WHERE workspace_id=@w)
            FROM chronicle_gate.anonymous_demo_sessions WHERE session_id=@s
            """,conn))
        {
            query.Parameters.AddWithValue("w",a.Scope.WorkspaceId);
            query.Parameters.AddWithValue("s",a.Scope.SessionId);
            await using var row=await query.ExecuteReaderAsync(ct);
            Assert.True(await row.ReadAsync(ct));
            Assert.Equal(SHA256.HashData(Convert.FromHexString(a.Secret)),row.GetFieldValue<byte[]>(0));
            Assert.Equal(0L,row.GetInt64(1));
            Assert.Equal(0L,row.GetInt64(2));
        }

        // Rollback releases action reservation; invalid proofs consume nothing.
        await using (var conn=await database.OpenConnectionAsync(ct))
        await using (var tx=await conn.BeginTransactionAsync(ct))
        {
            Assert.Null(await store.ConsumeActionAsync(tx,a.Scope.SessionId,b.Secret,ct));
            Assert.Equal(a.Scope,await store.ConsumeActionAsync(tx,a.Scope.SessionId,a.Secret,ct));
            await tx.RollbackAsync(ct);
        }
        var consumed=await Task.WhenAll(Enumerable.Range(0,40).Select(async i=>
        {
            await using var conn=await database.OpenConnectionAsync(ct);
            await using var tx=await conn.BeginTransactionAsync(ct);
            var scope=await (i%2==0?store:otherStore).ConsumeActionAsync(tx,a.Scope.SessionId,a.Secret,ct);
            await tx.CommitAsync(ct);
            return scope;
        }));
        Assert.Equal(32,consumed.Count(x=>x==a.Scope));
        Assert.Equal(8,consumed.Count(x=>x is null));
        Assert.False(await store.RevokeAsync(a.Scope.SessionId,b.Secret,ct));
        Assert.True(await store.RevokeAsync(a.Scope.SessionId,a.Secret,ct));
        Assert.False(await store.RevokeAsync(a.Scope.SessionId,a.Secret,ct));
        Assert.Null(await store.AuthenticateAsync(a.Scope.SessionId,a.Secret,ct));
        Assert.Equal(b.Scope,await store.AuthenticateAsync(b.Scope.SessionId,b.Secret,ct));

        // Test fixture advances admission timestamps (no production reset path).
        await Sql("""
            UPDATE chronicle_gate.anonymous_demo_sessions
            SET issued_at=clock_timestamp()-interval '2 minutes',
                expires_at=clock_timestamp()+interval '10 minutes'
            """);
        var second=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>store.TryCreateAsync(ct)));
        Assert.Equal(4,second.Count(x=>x.Status==DemoAdmission.Issued));
        await Sql("""
            UPDATE chronicle_gate.anonymous_demo_sessions
            SET issued_at=clock_timestamp()-interval '2 minutes',
                expires_at=clock_timestamp()+interval '10 minutes'
            """);
        Assert.Equal(DemoAdmission.Issued,(await store.TryCreateAsync(ct)).Status);
        Assert.Equal(DemoAdmission.ActiveCapacity,(await store.TryCreateAsync(ct)).Status);

        await Sql("""
            UPDATE chronicle_gate.anonymous_demo_sessions
            SET issued_at=clock_timestamp()-interval '16 minutes',
                expires_at=clock_timestamp()-interval '2 minutes'
            """);
        Assert.Null(await otherStore.AuthenticateAsync(b.Scope.SessionId,b.Secret,ct));
        await using (var conn=await database.OpenConnectionAsync(ct))
        await using (var tx=await conn.BeginTransactionAsync(ct))
        {
            Assert.Null(await store.ConsumeActionAsync(tx,b.Scope.SessionId,b.Secret,ct));
            await tx.RollbackAsync(ct);
        }

        // Fill retained tombstones in the disposable DB to exercise hard storage cap.
        await Sql("""
            WITH candidates AS MATERIALIZED (
                SELECT i AS slot, gen_random_uuid() AS workspace
                FROM generate_series(10,64) i
            ), seeded AS (
                INSERT INTO chronicle_gate.workspaces(workspace_id,display_name)
                SELECT workspace,'Anonymous synthetic demo' FROM candidates RETURNING workspace_id
            )
            INSERT INTO chronicle_gate.anonymous_demo_sessions
                (slot,session_id,workspace_id,proof_digest,issued_at,expires_at,revoked)
            SELECT c.slot,gen_random_uuid(),c.workspace,decode(repeat('00',32),'hex'),
                clock_timestamp()-interval '17 minutes',clock_timestamp()-interval '3 minutes',true
            FROM candidates c JOIN seeded s ON s.workspace_id=c.workspace
            """);
        Assert.Equal(DemoAdmission.StorageCapacity,(await store.TryCreateAsync(ct)).Status);
        await using (var conn=await database.OpenConnectionAsync(ct))
        await using (var count=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.anonymous_demo_sessions),
                (SELECT count(*) FROM chronicle_gate.workspaces)
            """,conn))
        await using (var row=await count.ExecuteReaderAsync(ct))
        {
            Assert.True(await row.ReadAsync(ct));
            Assert.Equal(64L,row.GetInt64(0));
            Assert.Equal(65L,row.GetInt64(1)); // 64 allocated + operator; denial cannot orphan a workspace.
        }

        async Task Sql(string sql)
        {
            await using var conn=await database.OpenConnectionAsync(ct);
            await using var cmd=new NpgsqlCommand(sql,conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
