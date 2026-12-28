using ChronicleGate.EventProcessor;
using ChronicleGate.Lineage;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Lineage.Tests;

public sealed class LineageGraphTests
{
    [Fact]
    public async Task MetadataGraphIsTenantScopedEvidenceBoundedAndInsertOnly()
    {
        await using var container=new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var cs=container.GetConnectionString();
        await using var tenant=new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync();
        await using var audit=new AuditMigrationContext(AuditMigrationContext.CreateOptions(cs));
        await audit.Database.MigrateAsync();
        await using var migration=new LineageMigrationContext(LineageMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync();

        var a=Guid.NewGuid(); var b=Guid.NewGuid();
        await using var conn=new NpgsqlConnection(cs); await conn.OpenAsync();
        await using (var seed=new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B')",conn))
        {
            seed.Parameters.AddWithValue("a",a); seed.Parameters.AddWithValue("b",b);
            await seed.ExecuteNonQueryAsync();
        }
        var graph=new LineageGraph(a); var other=new LineageGraph(b);
        var dataset=new LineageNode(Guid.NewGuid(),LineageNodeKind.Dataset);
        var field=new LineageNode(Guid.NewGuid(),LineageNodeKind.Field);
        var transform=new LineageNode(Guid.NewGuid(),LineageNodeKind.Transformation);
        var foreign=new LineageNode(Guid.NewGuid(),LineageNodeKind.Destination);
        var evidence=new AuditEvent(Guid.NewGuid(),AuditKind.StateChange,AuditOutcome.Recorded,null,
            field.NodeId,null,Guid.NewGuid(),null,null,null,DateTimeOffset.UtcNow);
        var otherEvidence=evidence with { EventId=Guid.NewGuid() };
        var observed=new LineageEdge(Guid.NewGuid(),dataset.NodeId,field.NodeId,LineageRelation.Contains,
            LineageConfidence.Observed,evidence.EventId);
        var inferred=new LineageEdge(Guid.NewGuid(),field.NodeId,transform.NodeId,LineageRelation.Reads,
            LineageConfidence.Inferred,null);

        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.True(await graph.RegisterAsync(tx,dataset));
            Assert.True(await graph.RegisterAsync(tx,field));
            Assert.True(await graph.RegisterAsync(tx,transform));
            Assert.True(await other.RegisterAsync(tx,dataset));
            Assert.True(await other.RegisterAsync(tx,foreign));
            Assert.True(await new AuditJournal(a).AppendAsync(tx,evidence));
            Assert.True(await new AuditJournal(b).AppendAsync(tx,otherEvidence));
            Assert.True(await graph.AppendAsync(tx,observed));
            Assert.True(await graph.AppendAsync(tx,inferred));
            Assert.True(await other.AppendAsync(tx,observed with
                { TargetId=foreign.NodeId,EvidenceEventId=otherEvidence.EventId }));
            await tx.CommitAsync();
        }
        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.False(await graph.RegisterAsync(tx,dataset));
            Assert.False(await graph.AppendAsync(tx,observed));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>graph.RegisterAsync(tx,dataset with { Kind=LineageNodeKind.Source }));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>graph.AppendAsync(tx,observed with { Relation=LineageRelation.Reads }));
            await Assert.ThrowsAsync<ArgumentException>(()=>graph.AppendAsync(tx,observed with { EvidenceEventId=null }));
            await Assert.ThrowsAsync<ArgumentException>(()=>graph.AppendAsync(tx,inferred with { EvidenceEventId=evidence.EventId }));
            await Assert.ThrowsAsync<ArgumentException>(()=>graph.AppendAsync(tx,inferred with { TargetId=field.NodeId }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>graph.ReadNeighborhoodAsync(tx,field.NodeId,129));

            var result=Assert.IsType<LineageNeighborhood>(await graph.ReadNeighborhoodAsync(tx,field.NodeId));
            Assert.Equal(field,result.Root);
            Assert.False(result.Truncated);
            Assert.Equal(2,result.Neighbors.Count);
            Assert.Contains(result.Neighbors,n=>n.Edge==observed && n.Source==dataset && n.Target==field);
            Assert.Contains(result.Neighbors,n=>n.Edge==inferred && n.Source==field && n.Target==transform);
            var bounded=Assert.IsType<LineageNeighborhood>(await graph.ReadNeighborhoodAsync(tx,field.NodeId,1));
            Assert.True(bounded.Truncated);
            Assert.Equal(result.Neighbors[0],Assert.Single(bounded.Neighbors));
            Assert.Null(await graph.ReadNeighborhoodAsync(tx,foreign.NodeId));
            Assert.Null(await graph.ReadNeighborhoodAsync(tx,Guid.NewGuid()));
            Assert.Null(await other.ReadNeighborhoodAsync(tx,field.NodeId));
            var isolated=Assert.IsType<LineageNeighborhood>(await other.ReadNeighborhoodAsync(tx,dataset.NodeId));
            Assert.Equal(foreign,Assert.Single(isolated.Neighbors).Target);
            await tx.CommitAsync();
        }
        await FailsFk(observed with { EdgeId=Guid.NewGuid(),TargetId=foreign.NodeId });
        await FailsFk(observed with { EdgeId=Guid.NewGuid(),EvidenceEventId=otherEvidence.EventId });
        await FailsFk(observed with { EdgeId=Guid.NewGuid(),EvidenceEventId=Guid.NewGuid() });

        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.True(await graph.RegisterAsync(tx,new(Guid.NewGuid(),LineageNodeKind.Source)));
            var temporary=inferred with { EdgeId=Guid.NewGuid() };
            Assert.True(await graph.AppendAsync(tx,temporary));
            await tx.RollbackAsync();
        }
        await using (var tx=await conn.BeginTransactionAsync())
        {
            var after=Assert.IsType<LineageNeighborhood>(await graph.ReadNeighborhoodAsync(tx,field.NodeId));
            Assert.Equal(2,after.Neighbors.Count);
            await tx.CommitAsync();
        }
        // DB-level protections also hold when bypassing the repository.
        await using (var sql=new NpgsqlCommand("UPDATE chronicle_gate.lineage_edges SET relation=5 WHERE workspace_id=@a",conn))
        {
            sql.Parameters.AddWithValue("a",a);
            await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteNonQueryAsync());
        }
        await using (var sql=new NpgsqlCommand("UPDATE chronicle_gate.lineage_nodes SET kind=5 WHERE workspace_id=@a",conn))
        {
            sql.Parameters.AddWithValue("a",a);
            await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteNonQueryAsync());
        }
        await migration.GetService<IMigrator>().MigrateAsync("0");
        await migration.Database.MigrateAsync();
        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.Null(await graph.ReadNeighborhoodAsync(tx,dataset.NodeId));
            await tx.CommitAsync();
        }

        async Task FailsFk(LineageEdge invalid)
        {
            await using var tx=await conn.BeginTransactionAsync();
            var ex=await Assert.ThrowsAsync<PostgresException>(()=>graph.AppendAsync(tx,invalid));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation,ex.SqlState);
            await tx.RollbackAsync();
        }
    }
}
