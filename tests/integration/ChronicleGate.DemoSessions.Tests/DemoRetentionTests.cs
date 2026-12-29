using ChronicleGate.DemoSessions;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.DemoSessions.Tests;

public sealed class DemoRetentionTests
{
    [Fact]
    public async Task EmptyManagedWorkspaceRetentionIsAtomicBoundedAndCannotDeleteDependentOrOperatorData()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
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
        var peer=new AnonymousDemoSessions(database);

        // Twelve distinct service-issued workspaces. Time advances only in this disposable DB.
        var sessions=new List<IssuedDemoSession>();
        for (int batch=0;batch<3;batch++)
        {
            for (int i=0;i<4;i++)
            {
                var result=await store.TryCreateAsync(ct);
                Assert.Equal(DemoAdmission.Issued,result.Status);
                sessions.Add(Assert.IsType<IssuedDemoSession>(result.Session));
            }
            // This early statement has no parameters, and does not use the later fixture IDs.
            await using var advanceConnection=await database.OpenConnectionAsync(ct);
            await using var advance=new NpgsqlCommand("""
                UPDATE chronicle_gate.anonymous_demo_sessions
                SET issued_at=clock_timestamp()-interval '16 minutes',expires_at=clock_timestamp()-interval '2 minutes'
                """,advanceConnection);
            await advance.ExecuteNonQueryAsync(ct);
        }
        var protectedSession=sessions[0];
        var oldSession=sessions[1];
        var renamedSession=sessions[2];
        var operatorWorkspace=Guid.NewGuid();

        // A dependent identity is never deleted, even when the associated lease is expired.
        // A legacy/unmarked row, renamed workspace and unrelated workspace with identical
        // display name are retained; mutable names alone do not prove managed ownership.
        await Sql("""
            INSERT INTO chronicle_gate.workspaces VALUES (@operator,'Anonymous synthetic demo');
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
                VALUES (@protected_workspace,gen_random_uuid(),'human','Keep this identity');
            UPDATE chronicle_gate.anonymous_demo_sessions
                SET issued_at=clock_timestamp()-interval '30 minutes',
                    expires_at=clock_timestamp()-interval '16 minutes'
                WHERE session_id=@protected;
            UPDATE chronicle_gate.anonymous_demo_sessions SET retention_managed=false WHERE session_id=@legacy;
            UPDATE chronicle_gate.workspaces SET display_name='Operator-managed' WHERE workspace_id=@renamed;
            """);
        var first=await store.CleanupExpiredEmptyWorkspacesAsync(ct);
        Assert.Equal(8,first.Removed);
        Assert.Equal(1,first.RetainedWithDependencies);
        var rest=await peer.CleanupExpiredEmptyWorkspacesAsync(ct);
        Assert.Equal(1,rest.Removed);
        Assert.Equal(1,rest.RetainedWithDependencies);
        Assert.Equal(3L,await Count("SELECT count(*) FROM chronicle_gate.anonymous_demo_sessions"));
        Assert.Equal(4L,await Count("SELECT count(*) FROM chronicle_gate.workspaces"));
        Assert.Equal(1L,await Count("SELECT count(*) FROM chronicle_gate.identities WHERE workspace_id=@protected_workspace"));
        Assert.Equal(1L,await Count("SELECT count(*) FROM chronicle_gate.workspaces WHERE workspace_id=@operator"));
        foreach (var session in sessions)
            Assert.Null(await peer.AuthenticateAsync(session.Scope.SessionId,session.Secret,ct));

        // New allocation can use a vacated numeric slot, but receives fresh IDs and proof.
        var fresh=new List<IssuedDemoSession>();
        for (int i=0;i<4;i++)
            fresh.Add(Assert.IsType<IssuedDemoSession>((await peer.TryCreateAsync(ct)).Session));
        Assert.Equal(4,fresh.Select(x=>x.Scope.WorkspaceId).Distinct().Count());
        Assert.All(fresh,x=>Assert.DoesNotContain(sessions,s=>s.Scope.WorkspaceId==x.Scope.WorkspaceId || s.Scope.SessionId==x.Scope.SessionId));
        Assert.True(await store.RevokeAsync(fresh[0].Scope.SessionId,fresh[0].Secret,ct));
        // A recently issued lease with deliberately shortened expiry cannot be cleaned
        // to defeat the rolling creation cap. The active sessions remain intact too.
        await using (var conn=await database.OpenConnectionAsync(ct))
        await using (var cmd=new NpgsqlCommand("""
            UPDATE chronicle_gate.anonymous_demo_sessions SET issued_at=clock_timestamp()-interval '10 seconds',
                expires_at=clock_timestamp()-interval '1 second' WHERE session_id=@s
            """,conn))
        {
            cmd.Parameters.AddWithValue("s",fresh[0].Scope.SessionId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        Assert.Equal(0,(await peer.CleanupExpiredEmptyWorkspacesAsync(ct)).Removed);
        Assert.Equal(DemoAdmission.RateLimited,(await store.TryCreateAsync(ct)).Status);
        Assert.Equal(fresh[1].Scope,await store.AuthenticateAsync(fresh[1].Scope.SessionId,fresh[1].Secret,ct));

        // Future unsafe schema changes must not silently cascade-delete data. This disposable
        // fixture introduces a cascading FK and confirms maintenance aborts without changes.
        await Sql("""
            CREATE TABLE chronicle_gate.retention_unsafe_fixture(
                workspace_id uuid REFERENCES chronicle_gate.workspaces(workspace_id) ON DELETE CASCADE);
            INSERT INTO chronicle_gate.retention_unsafe_fixture VALUES (@protected_workspace);
            UPDATE chronicle_gate.anonymous_demo_sessions
                SET issued_at=clock_timestamp()-interval '20 minutes',expires_at=clock_timestamp()-interval '6 minutes'
                WHERE retention_managed;
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.CleanupExpiredEmptyWorkspacesAsync(ct));
        Assert.Equal(1L,await Count("SELECT count(*) FROM chronicle_gate.retention_unsafe_fixture"));
        Assert.Equal(7L,await Count("SELECT count(*) FROM chronicle_gate.anonymous_demo_sessions"));
        Assert.Equal(8L,await Count("SELECT count(*) FROM chronicle_gate.workspaces"));

        async Task Sql(string sql)
        {
            await using var conn=await database.OpenConnectionAsync(ct);
            await using var cmd=new NpgsqlCommand(sql,conn);
            Parameters(cmd);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        async Task<long> Count(string sql)
        {
            await using var conn=await database.OpenConnectionAsync(ct);
            await using var cmd=new NpgsqlCommand(sql,conn);
            Parameters(cmd);
            return (long)(await cmd.ExecuteScalarAsync(ct))!;
        }

        void Parameters(NpgsqlCommand cmd)
        {
            cmd.Parameters.AddWithValue("operator",operatorWorkspace);
            cmd.Parameters.AddWithValue("protected_workspace",protectedSession.Scope.WorkspaceId);
            cmd.Parameters.AddWithValue("protected",protectedSession.Scope.SessionId);
            cmd.Parameters.AddWithValue("legacy",oldSession.Scope.SessionId);
            cmd.Parameters.AddWithValue("renamed",renamedSession.Scope.WorkspaceId);
        }
    }
    [Fact]
    public async Task ManagedRunRetirementPreservesUnknownDependenciesAndRollsBackTogether()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct=deadline.Token;
        await using var container=new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync(ct);
        var cs=container.GetConnectionString();
        await using var tenant=new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var migration=new DemoSessionMigrationContext(DemoSessionMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync(ct);
        await using var database=NpgsqlDataSource.Create(cs);
        var store=new AnonymousDemoSessions(database);
        var removable=Assert.IsType<IssuedDemoSession>((await store.TryCreateAsync(ct)).Session);
        var protectedLease=Assert.IsType<IssuedDemoSession>((await store.TryCreateAsync(ct)).Session);
        var active=Assert.IsType<IssuedDemoSession>((await store.TryCreateAsync(ct)).Session);
        var removableRun=Guid.NewGuid();
        var protectedRun=Guid.NewGuid();
        var activeRun=Guid.NewGuid();
        foreach (var pair in new[]{(removable,removableRun),(protectedLease,protectedRun),(active,activeRun)})
        {
            await using var conn=await database.OpenConnectionAsync(ct);
            await using var tx=await conn.BeginTransactionAsync(ct);
            var scope=await store.ConsumeActionAsync(tx,pair.Item1.Scope.SessionId,pair.Item1.Secret,ct);
            Assert.NotNull(scope);
            await store.RecordRunAsync(tx,scope!,pair.Item2,System.Text.Json.JsonSerializer.Serialize(new {runId=pair.Item2}),ct);
            await tx.CommitAsync(ct);
        }
        // A reserved action and its run disappear together on rollback.
        var rolledBack=Guid.NewGuid();
        await using (var conn=await database.OpenConnectionAsync(ct))
        await using (var tx=await conn.BeginTransactionAsync(ct))
        {
            var scope=await store.ConsumeActionAsync(tx,active.Scope.SessionId,active.Secret,ct);
            await store.RecordRunAsync(tx,scope!,rolledBack,System.Text.Json.JsonSerializer.Serialize(new {runId=rolledBack}),ct);
            await tx.RollbackAsync(ct);
        }
        Assert.Null((await store.ReadRunAsync(active.Scope.SessionId,active.Secret,rolledBack,ct)).Payload);
        await using var db=await database.OpenConnectionAsync(ct);
        await using (var expire=new NpgsqlCommand("""
            UPDATE chronicle_gate.anonymous_demo_sessions SET issued_at=clock_timestamp()-interval '16 minutes',
                expires_at=clock_timestamp()-interval '2 minutes' WHERE session_id IN (@a,@b);
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
                VALUES (@w,gen_random_uuid(),'human','Keep this identity');
            """,db))
        {
            expire.Parameters.AddWithValue("a",removable.Scope.SessionId);
            expire.Parameters.AddWithValue("b",protectedLease.Scope.SessionId);
            expire.Parameters.AddWithValue("w",protectedLease.Scope.WorkspaceId);
            await expire.ExecuteNonQueryAsync(ct);
        }
        Assert.False((await store.ReadRunAsync(removable.Scope.SessionId,removable.Secret,removableRun,ct)).Authorized);
        Assert.Equal(0,(await store.CleanupExpiredEmptyWorkspacesAsync(ct)).Removed);
        var retired=await store.CleanupExpiredManagedWorkspacesAsync(ct);
        Assert.Equal(new DemoRetentionResult(1,1),retired);
        await using var count=new NpgsqlCommand("SELECT count(*) FROM chronicle_gate.anonymous_scenario_runs WHERE run_id=@r",db);
        count.Parameters.AddWithValue("r",removableRun);
        Assert.Equal(0L,(long)(await count.ExecuteScalarAsync(ct))!);
        count.Parameters["r"].Value=protectedRun;
        Assert.Equal(1L,(long)(await count.ExecuteScalarAsync(ct))!);
        Assert.NotNull((await store.ReadRunAsync(active.Scope.SessionId,active.Secret,activeRun,ct)).Payload);
        // Unknown cascading dependency on runs must abort before any removal.
        await using (var unsafeSchema=new NpgsqlCommand("""
            CREATE TABLE chronicle_gate.unsafe_run_dependency(run_id uuid REFERENCES chronicle_gate.anonymous_scenario_runs(run_id) ON DELETE CASCADE);
            """,db))
            await unsafeSchema.ExecuteNonQueryAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.CleanupExpiredManagedWorkspacesAsync(ct));
    }

}
